package main

import (
	"bufio"
	"bytes"
	"context"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"sync"
	"time"
)

const scanEvery = 15 * time.Second

// containerLogs her konteyner için tek bir "logs" akışı tutar; kopunca kaldığı damgadan sürer.
type containerLogs struct {
	d    *docker
	f    filter
	st   *state
	host []kv
	out  chan<- *record

	mu      sync.Mutex
	active  map[string]bool
	drained map[string]bool // durmuş ve sonuna kadar okunmuş
	blocked map[string]time.Time
	read    map[string]position // bu çalışmada okunan yer; teslim edilenin (state) ilerisinde olabilir
	wg      sync.WaitGroup
}

func (l *containerLogs) changed(id string) {
	l.mu.Lock()
	delete(l.drained, id)
	l.mu.Unlock()
}

func (l *containerLogs) run(ctx context.Context) {
	l.active, l.drained, l.blocked, l.read = map[string]bool{}, map[string]bool{}, map[string]time.Time{}, map[string]position{}
	failed := false
	tick := time.NewTicker(scanEvery)
	defer tick.Stop()
	defer l.wg.Wait()
	for {
		all, err := l.d.containers(ctx)
		if err != nil && !failed && ctx.Err() == nil {
			logf("cannot read the containers: %v", err)
		}
		failed = err != nil
		seen := map[string]bool{}
		for i := range all {
			c := &all[i]
			seen[c.ID] = true
			if c.allowed(l.f, "logs") {
				l.st.touch("docker:" + c.ID + ":1")
				l.st.touch("docker:" + c.ID + ":2")
				l.start(ctx, c)
			}
		}
		if err == nil {
			l.mu.Lock()
			for id := range l.drained {
				if !seen[id] {
					delete(l.drained, id)
				}
			}
			for key := range l.read {
				if !seen[key[7:len(key)-2]] {
					delete(l.read, key)
				}
			}
			l.mu.Unlock()
		}
		select {
		case <-ctx.Done():
			return
		case <-tick.C:
		case <-l.d.wake:
		}
	}
}

func (l *containerLogs) start(ctx context.Context, c *container) {
	running := c.State == "running" || c.State == "paused" || c.State == "restarting"
	l.mu.Lock()
	defer l.mu.Unlock()
	if running {
		delete(l.drained, c.ID)
	}
	if c.State == "created" || l.active[c.ID] || l.drained[c.ID] || time.Now().Before(l.blocked[c.ID]) {
		return
	}
	l.active[c.ID] = true
	l.wg.Add(1)
	go func() {
		defer l.wg.Done()
		err := l.follow(ctx, c, running)
		if running {
			sleep(ctx, time.Second) // akış hemen kapanıyorsa boş yere dönmesin
		}
		l.mu.Lock()
		defer l.mu.Unlock()
		delete(l.active, c.ID)
		var api *apiError
		switch {
		case ctx.Err() != nil:
		case errors.As(err, &api) && api.Code != 404:
			// Örneğin "none" veya "fluentd" log sürücüsü okunamaz
			logf("cannot read the logs of container %s, trying again in 10 minutes: %v", c.name(), err)
			l.blocked[c.ID] = time.Now().Add(10 * time.Minute)
		case err == nil && !running:
			l.drained[c.ID] = true
		case err == nil:
			select { // akış bitti: durdu mu, yeniden mi başladı, hemen bak
			case l.d.wake <- struct{}{}:
			default:
			}
		}
	}()
}

// mark bir çıkışın (stdout veya stderr) son okunan damgasıdır. İki çıkışın damgaları birbirine göre
// geri gidebildiği için ayrı tutulur.
type mark struct {
	key  string
	time int64
	same int
	// Yeniden açılışta aynı damgadan atlanacak satır sayısı
	skipAt   int64
	skipSame int
}

func (m *mark) fresh(t int64) bool {
	if t < m.skipAt {
		return false
	}
	if t == m.skipAt && m.skipSame > 0 {
		m.skipSame--
		return false
	}
	if t == m.time {
		m.same++
	} else {
		m.time, m.same = t, 1
	}
	return true
}

func (l *containerLogs) follow(ctx context.Context, c *container, live bool) error {
	x, err := l.d.inspect(ctx, c)
	if err != nil {
		return err
	}
	marks := [2]mark{{key: "docker:" + c.ID + ":1"}, {key: "docker:" + c.ID + ":2"}}
	since, latest := l.st.start, int64(0)
	for i := range marks {
		l.mu.Lock()
		p, ok := l.read[marks[i].key]
		l.mu.Unlock()
		if !ok {
			p, ok = l.st.get(marks[i].key)
		}
		if ok {
			marks[i].time, marks[i].same, marks[i].skipAt, marks[i].skipSame = p.Time, p.Same, p.Time, p.Same
			latest = max(latest, p.Time)
		}
	}
	if latest > 0 {
		// Biraz geriden istenir: bazı sürümler saniyenin kesrini yuvarlar, fazlası yukarıda atlanır
		since = latest - int64(2*time.Second)
		for i := range marks {
			marks[i].skipAt = max(marks[i].skipAt, since)
		}
	}
	ctx, cancel := context.WithCancel(ctx)
	defer cancel()
	body, err := l.d.open(ctx, fmt.Sprintf("/containers/%s/logs?stdout=1&stderr=1&timestamps=1&follow=%t&since=%d.%09d", c.ID, live, since/1e9, since%1e9))
	if err != nil {
		return err
	}
	defer body.Close()
	defer func() {
		l.mu.Lock()
		for _, m := range marks {
			if m.time > 0 {
				l.read[m.key] = position{Time: m.time, Same: m.same}
			}
		}
		l.mu.Unlock()
	}()

	res := &resource{containerAttrs(c, l.host)}
	emit := func(r *record) bool {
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
	var mu sync.Mutex
	joins := [2]joiner{{emit: emit}, {emit: emit}}
	streams := [2]string{"stdout", "stderr"}
	line := func(i int, raw []byte, at int64) bool {
		if !marks[i].fresh(at) {
			return true
		}
		r := &record{Time: at, Res: res, Attrs: []kv{str("log.iostream", streams[i])}, Pos: &position{Key: marks[i].key, Time: marks[i].time, Same: marks[i].same}}
		mu.Lock()
		defer mu.Unlock()
		return joins[i].add(cleanLine(raw), "", r)
	}
	// Bekleyen kayıt, arkası gelmeyince kendiliğinden gönderilir
	idle := make(chan struct{})
	go func() {
		defer close(idle)
		for sleep(ctx, joinWait) {
			mu.Lock()
			joins[0].idle()
			joins[1].idle()
			mu.Unlock()
		}
	}()
	if x.Config.Tty {
		err = readPlain(body, func(b []byte, at int64) bool { return line(0, b, at) })
	} else {
		err = readFrames(body, line)
	}
	stopped := ctx.Err() != nil
	cancel2 := func() { cancel(); <-idle }
	if stopped {
		// Kapanış: bekleyen kaydın konumu ilerlemedi, sonraki açılışta bütün olarak yeniden okunur
		cancel2()
		return ctx.Err()
	}
	mu.Lock()
	joins[0].flush()
	joins[1].flush()
	mu.Unlock()
	cancel2()
	if errors.Is(err, io.EOF) || errors.Is(err, io.ErrUnexpectedEOF) {
		err = nil
	}
	return err
}

// splitStamp satır başındaki RFC 3339 damgasını ayırır.
func splitStamp(b []byte) (int64, []byte, bool) {
	i := bytes.IndexByte(b, ' ')
	if i < 0 {
		i = len(bytes.TrimRight(b, "\r\n")) // boş satır: yalnızca damga
	}
	if i < 20 || i > 36 {
		return 0, b, false
	}
	t, err := time.Parse(time.RFC3339Nano, string(b[:i]))
	if err != nil {
		return 0, b, false
	}
	return t.UnixNano(), b[min(i+1, len(b)):], true
}

// readFrames Docker'ın çoğullanmış akışını okur: 1 bayt çıkış, 3 bayt boş, 4 bayt uzunluk, sonra içerik.
// 16 KB'den uzun satır birkaç çerçevede gelir ve yalnızca sonuncusu satır sonuyla biter.
func readFrames(in io.Reader, line func(stream int, b []byte, at int64) bool) error {
	r := bufio.NewReaderSize(in, 16<<10)
	var part [2][]byte
	var stamp [2]int64
	var head [8]byte
	var buf []byte
	for {
		if _, err := io.ReadFull(r, head[:]); err != nil {
			// Yarım satır ancak akış düzgün bittiyse gönderilir; kopmada baştan okunur
			for i := range part {
				if err == io.EOF && len(part[i]) > 0 {
					line(i, part[i], stamp[i])
				}
			}
			return err
		}
		size := int(binary.BigEndian.Uint32(head[4:]))
		if head[0] > 3 || head[1]|head[2]|head[3] != 0 || size > 64<<20 {
			return errors.New("the log stream is not in the expected form")
		}
		i := 0
		if head[0] >= 2 {
			i = 1
		}
		keep := min(size, maxLine+64)
		if cap(buf) < keep {
			buf = make([]byte, keep)
		}
		buf = buf[:keep]
		if _, err := io.ReadFull(r, buf); err != nil {
			return err
		}
		if _, err := io.CopyN(io.Discard, r, int64(size-keep)); err != nil {
			return err
		}
		if head[0] == 3 {
			return fmt.Errorf("Docker reported: %s", bytes.TrimSpace(buf))
		}
		// Bir çerçeve genelde tek satırdır, ama birden çok satır taşıması da geçerlidir
		for rest := buf; len(rest) > 0; {
			b := rest
			end := bytes.IndexByte(rest, '\n')
			if end >= 0 {
				b, rest = rest[:end+1], rest[end+1:]
			} else {
				rest = nil
			}
			if at, text, ok := splitStamp(b); ok {
				if len(part[i]) == 0 {
					stamp[i] = at
				}
				b = text
			} else if len(part[i]) == 0 && stamp[i] == 0 {
				stamp[i] = time.Now().UnixNano()
			}
			whole := end >= 0 || size > keep
			if whole && len(part[i]) == 0 {
				if !line(i, b, stamp[i]) {
					return context.Canceled
				}
				continue
			}
			if room := maxLine + 64 - len(part[i]); room > 0 {
				part[i] = append(part[i], b[:min(len(b), room)]...)
			}
			if whole {
				ok := line(i, part[i], stamp[i])
				if part[i] = part[i][:0]; cap(part[i]) > 64<<10 {
					part[i] = nil
				}
				if !ok {
					return context.Canceled
				}
			}
		}
		if cap(buf) > 64<<10 {
			buf = nil
		}
	}
}

// readPlain terminalli (tty) konteynerin çerçevesiz akışını okur.
func readPlain(in io.Reader, line func([]byte, int64) bool) error {
	return readLines(bufio.NewReaderSize(in, 16<<10), func(b []byte) bool {
		at, text, ok := splitStamp(b)
		if !ok {
			at = time.Now().UnixNano()
		}
		return line(text, at)
	})
}

// readLines satırın sığmayan kısmını atar; dönen dilim yalnızca çağrı boyunca geçerlidir.
func readLines(r *bufio.Reader, line func([]byte) bool) error {
	var long []byte
	for {
		b, err := r.ReadSlice('\n')
		if err == bufio.ErrBufferFull {
			if len(long) <= maxLine {
				long = append(long, b...)
			}
			continue
		}
		if len(long) > 0 {
			b, long = append(long, b...), nil
		}
		if len(b) > 0 && !line(b) {
			return context.Canceled
		}
		if err != nil {
			return err
		}
	}
}
