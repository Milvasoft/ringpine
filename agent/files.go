package main

import (
	"bufio"
	"context"
	"encoding/hex"
	"hash/fnv"
	"io"
	"os"
	"path/filepath"
	"runtime"
	"sort"
	"strings"
	"time"
)

const headBytes = 256

// fileLogs düz dosyaları yoklayarak izler: bildirim (inotify) ağ disklerinde ve bağlanmış dizinlerde güvenilir değildir.
type fileLogs struct {
	c     *config
	st    *state
	out   chan<- *record
	tails map[string]*tail
	first bool
}

type tail struct {
	path   string
	pos    position
	f      *os.File
	info   os.FileInfo
	r      *bufio.Reader
	part   []byte
	partN  int64 // satır sonu beklenen baytlar, sınırı aşıp atılanlar dahil
	res    *resource
	join   joiner
	broken bool
	size   int64 // son yoklamadaki boy
	last   int64 // son görülen satır damgası; damgasız satır (yığın izinin devamı) onu alır
}

func (l *fileLogs) run(ctx context.Context) {
	l.tails, l.first = map[string]*tail{}, true
	defer func() {
		for _, t := range l.tails {
			t.close()
		}
	}()
	next := time.Time{}
	for {
		if !time.Now().Before(next) {
			l.scan(ctx)
			next = time.Now().Add(10 * time.Second)
		}
		for _, t := range l.tails {
			if !l.poll(ctx, t) {
				return
			}
			if !t.join.idle() {
				return
			}
		}
		if !sleep(ctx, time.Second) {
			return
		}
	}
}

func (l *fileLogs) scan(ctx context.Context) {
	seen := map[string]bool{}
	for _, src := range l.c.Files {
		known := true
		mark := "glob:" + src.Glob
		if _, ok := l.st.get(mark); !ok {
			known = false
		}
		l.st.set(position{Key: mark})
		paths, _ := filepath.Glob(src.Glob)
		for _, p := range paths {
			if seen[p] || l.skip(p) {
				continue
			}
			i, err := os.Stat(p)
			if err != nil || !i.Mode().IsRegular() {
				continue
			}
			seen[p] = true
			if l.tails[p] != nil {
				continue
			}
			t := &tail{path: p, res: l.resource(src, p)}
			t.join.emit = func(r *record) bool {
				if ctx.Err() != nil {
					return false
				}
				select {
				case l.out <- r:
					return true
				case <-ctx.Done():
					return false
				}
			}
			saved, ok := l.st.get("file:" + p)
			t.pos = saved
			switch {
			case ok:
				if !l.resume(ctx, t) {
					return
				}
			case l.first && !known:
				// Kalıp ilk kez izleniyor: eski içerik gönderilmez
				t.pos.Offset = i.Size()
				if f, err := openShared(p); err == nil {
					t.pos.Head, t.pos.HeadN = headOf(f, t.pos.Offset)
					f.Close()
				}
				l.st.set(t.pos)
			}
			l.tails[p] = t
		}
	}
	for p, t := range l.tails {
		if !seen[p] && t.f == nil {
			delete(l.tails, p)
		}
		l.st.touch("file:" + p)
	}
	l.first = false
}

func (l *fileLogs) skip(p string) bool {
	if l.c.DataDir != "" {
		// Ajanın kendi dosyaları döngü yaratırdı
		if rel, err := filepath.Rel(l.c.DataDir, p); err == nil && !strings.HasPrefix(rel, "..") {
			return true
		}
	}
	for _, x := range l.c.FilesExclude {
		if wild(x, p) || wild(x, filepath.Base(p)) {
			return true
		}
	}
	switch strings.ToLower(filepath.Ext(p)) {
	case ".gz", ".xz", ".zst", ".bz2", ".zip":
		return true
	}
	return false
}

func (l *fileLogs) resource(src fileSource, p string) *resource {
	shown := p
	if l.c.Root != "/" && strings.HasPrefix(p, l.c.Root+"/") {
		shown = strings.TrimPrefix(p, l.c.Root)
	}
	name := src.Service
	if name == "" {
		// /var/log/nginx/access.log → nginx, /var/log/auth.log → auth
		dir := filepath.Base(filepath.Dir(p))
		if name = dir; dir == "log" || dir == "logs" || dir == "." || dir == string(filepath.Separator) {
			name = strings.TrimSuffix(filepath.Base(p), filepath.Ext(p))
		}
	}
	return &resource{append([]kv{str("service.name", name), str("log.file.path", shown)}, logHost(l.c)...)}
}

// headOf dosyayı adından bağımsız tanımak için ilk baytların özetidir; yalnızca okunmuş kısım kullanılır.
func headOf(f *os.File, offset int64) (string, int) {
	n := int(min(offset, headBytes))
	b := make([]byte, n)
	if n == 0 {
		return "", 0
	}
	if _, err := f.ReadAt(b, 0); err != nil {
		return "", 0
	}
	h := fnv.New64a()
	h.Write(b)
	return hex.EncodeToString(h.Sum(nil)), n
}

func same(f *os.File, p position) bool {
	i, err := f.Stat()
	if err != nil || i.Size() < p.Offset {
		return false
	}
	h, n := headOf(f, int64(p.HeadN))
	return h == p.Head && n == p.HeadN
}

// resume ajan kapalıyken dosya döndürüldüyse önce eski dosyanın kalanını bulup okur.
func (l *fileLogs) resume(ctx context.Context, t *tail) bool {
	f, err := openShared(t.path)
	if err == nil {
		ok := same(f, t.pos)
		f.Close()
		if ok {
			return true
		}
	}
	// app.log.1, app.log-20260102, app-20260102.log
	var old []string
	ext := filepath.Ext(t.path)
	for _, sep := range []string{".", "-"} {
		found, _ := filepath.Glob(escapeGlob(t.path) + sep + "*")
		more, _ := filepath.Glob(escapeGlob(strings.TrimSuffix(t.path, ext)) + sep + "*" + escapeGlob(ext))
		old = append(append(old, found...), more...)
	}
	sort.Strings(old)
	for _, p := range old {
		if p == t.path || l.skip(p) {
			continue
		}
		f, err := openShared(p)
		if err != nil {
			continue
		}
		if t.pos.HeadN == 0 || !same(f, t.pos) {
			f.Close()
			continue
		}
		t.use(f)
		if !l.read(ctx, t) || !t.end() {
			return false
		}
		break
	}
	t.close()
	t.pos = position{Key: t.pos.Key}
	return true
}

func escapeGlob(p string) string {
	if runtime.GOOS == "windows" {
		return p // orada kaçış yoktur ve \ ayraçtır
	}
	return strings.NewReplacer(`\`, `\\`, "*", `\*`, "?", `\?`, "[", `\[`).Replace(p)
}

func (t *tail) use(f *os.File) {
	t.f = f
	t.info, _ = f.Stat()
	f.Seek(t.pos.Offset, io.SeekStart)
	t.r = bufio.NewReaderSize(f, 16<<10)
	t.part, t.partN = t.part[:0], 0
}

func (t *tail) close() {
	if t.f != nil {
		t.f.Close()
	}
	t.f, t.r = nil, nil
}

// end dosya bitti: satır sonu olmayan son parça da artık bir satırdır.
func (t *tail) end() bool {
	if t.partN > 0 && !t.line() {
		return false
	}
	return t.join.flush()
}

func (t *tail) line() bool {
	t.pos.Offset += t.partN
	if t.pos.HeadN < headBytes && int64(t.pos.HeadN) < t.pos.Offset {
		t.pos.Head, t.pos.HeadN = headOf(t.f, t.pos.Offset)
	}
	p := t.pos
	r := &record{Time: time.Now().UnixNano(), Res: t.res, Pos: &p}
	text := cleanLine(t.part)
	if t.part, t.partN = t.part[:0], 0; cap(t.part) > 64<<10 {
		t.part = nil
	}
	if at, ok := lineTime(text); ok {
		r.Time, t.last = at, at
	} else if t.last > 0 {
		r.Time = t.last
	}
	return t.join.add(text, "", r)
}

func (l *fileLogs) read(ctx context.Context, t *tail) bool {
	for {
		b, err := t.r.ReadSlice('\n')
		t.partN += int64(len(b))
		if room := maxLine + 64 - len(t.part); room > 0 {
			t.part = append(t.part, b[:min(len(b), room)]...)
		}
		if err == nil {
			if !t.line() {
				return false
			}
			continue
		}
		if err != bufio.ErrBufferFull {
			return ctx.Err() == nil
		}
	}
}

// poll yeni satırları okur ve döndürmeyi iki biçimde tanır: dosya yeniden adlandırıldı (yol başka dosyayı
// gösteriyor) veya yerinde kısaltıldı (copytruncate).
func (l *fileLogs) poll(ctx context.Context, t *tail) bool {
	if t.f == nil {
		f, err := openShared(t.path)
		if err != nil {
			if !t.broken && !os.IsNotExist(err) {
				logf("cannot read %s: %v", t.path, err)
				t.broken = true
			}
			return true
		}
		t.broken = false
		t.use(f)
	}
	if i, err := t.f.Stat(); err == nil && i.Size() != t.size {
		t.size = i.Size()
		// Kısaltılıp iki yoklama arasında eski boyunu geçen dosya ancak başından tanınır
		if t.size < t.pos.Offset+t.partN || t.pos.HeadN > 0 && !same(t.f, t.pos) {
			if !t.join.flush() {
				return false
			}
			t.pos = position{Key: t.pos.Key}
			t.use(t.f)
		} else if t.pos.HeadN == 0 && t.partN > 0 {
			t.use(t.f) // henüz tam satır yok, karşılaştıracak baş da yok: yarım satırı baştan oku
		}
	}
	if !l.read(ctx, t) {
		return false
	}
	now, err := os.Stat(t.path)
	if err == nil && os.SameFile(now, t.info) {
		return true
	}
	if err != nil && !os.IsNotExist(err) {
		return true
	}
	// Eski dosyaya yazan süreç adı değiştikten sonra da kısa süre yazabilir: bir kez daha oku, sonra geç
	if !sleep(ctx, 200*time.Millisecond) || !l.read(ctx, t) || !t.end() {
		return false
	}
	t.close()
	t.pos = position{Key: t.pos.Key}
	return true
}

var stampForms = []string{time.RFC3339Nano, "2006-01-02T15:04:05.999999999", "2006-01-02 15:04:05.999999999Z07:00", "2006-01-02 15:04:05.999999999", "2006/01/02 15:04:05"}

// lineTime satırın başındaki tarihi okur. Dilimi yazmayan tarih makinenin saatine göredir.
func lineTime(s string) (int64, bool) {
	// nginx ve Apache erişim satırı: 10.0.0.1 - - [02/Jan/2026:15:04:05 +0300] "GET ...
	if i := strings.IndexByte(s, '['); i >= 0 && i < 200 && len(s) > i+27 && s[i+3] == '/' && s[i+27] == ']' {
		if t, err := time.Parse("02/Jan/2006:15:04:05 -0700", s[i+1:i+27]); err == nil {
			return t.UnixNano(), true
		}
	}
	s = strings.TrimLeft(s, "[")
	if len(s) < 19 || s[0] < '0' || s[0] > '9' || s[4] != '-' && s[4] != '/' {
		return 0, false
	}
	end := 19
	for end < len(s) && end < 40 && strings.IndexByte("0123456789.,:+-Z", s[end]) >= 0 {
		end++
	}
	text := strings.TrimRight(strings.Replace(s[:end], ",", ".", 1), ".:,-")
	for _, f := range stampForms {
		if t, err := time.ParseInLocation(f, text, time.Local); err == nil {
			// Yanlış dilim veya bozuk saat satırı geleceğe taşımasın
			if time.Until(t) > 5*time.Minute {
				return 0, false
			}
			return t.UnixNano(), true
		}
	}
	return 0, false
}
