package main

import (
	"bufio"
	"context"
	"encoding/json"
	"errors"
	"io"
	"os"
	"os/exec"
	"strconv"
	"strings"
	"sync"
	"time"
)

// journalLogs journalctl'in JSON çıktısını okur; journal dosya biçimini çözmek için C kitaplığı gerekirdi.
type journalLogs struct {
	c   *config
	st  *state
	out chan<- *record

	mu   sync.Mutex
	res  map[string]*resource
	last position
}

const ownUnit = "ringpine-agent.service"

func (l *journalLogs) run(ctx context.Context) {
	bin, err := exec.LookPath("journalctl")
	if err != nil {
		logf("the journal is on, but journalctl is not here; in a container this input does not work, see the README")
		return
	}
	l.res = map[string]*resource{}
	l.last, _ = l.st.get("journal")
	wait := time.Second
	for ctx.Err() == nil {
		began := time.Now()
		got, err := l.follow(ctx, bin)
		if ctx.Err() != nil {
			return
		}
		logf("journalctl ended, starting it again: %v", err)
		if !got && l.last.Cursor != "" {
			// İmlecin gösterdiği kayıt silinmiş olabilir: zamanından sür
			l.last.Cursor = ""
		}
		if time.Since(began) > time.Minute {
			wait = time.Second
		}
		if !sleep(ctx, wait) {
			return
		}
		wait = min(wait*2, time.Minute)
	}
}

func (l *journalLogs) args() []string {
	a := []string{"--output=json", "--all", "--follow", "--no-pager", "--quiet", "--lines=all",
		"--output-fields=MESSAGE,PRIORITY,_SYSTEMD_UNIT,_SYSTEMD_USER_UNIT,SYSLOG_IDENTIFIER,_PID,_TRANSPORT,CONTAINER_ID,CODE_FILE,CODE_LINE"}
	if l.last.Cursor != "" {
		return append(a, "--after-cursor="+l.last.Cursor)
	}
	since := l.last.Time + 1000 // mikrosaniye çözünürlüğü: son kaydın bir sonrası
	if l.last.Time == 0 {
		since = l.st.start
	}
	return append(a, "--since=@"+strconv.FormatFloat(float64(since)/1e9, 'f', 6, 64))
}

func (l *journalLogs) follow(ctx context.Context, bin string) (got bool, err error) {
	ctx, cancel := context.WithCancel(ctx)
	defer cancel()
	cmd := exec.CommandContext(ctx, bin, l.args()...)
	cmd.Env = append(os.Environ(), "LC_ALL=C")
	cmd.WaitDelay = 2 * time.Second
	var complaint tailBuffer
	cmd.Stderr = &complaint
	pipe, err := cmd.StdoutPipe()
	if err != nil {
		return false, err
	}
	if err := cmd.Start(); err != nil {
		return false, err
	}
	join := joiner{emit: func(r *record) bool {
		if ctx.Err() != nil {
			return false
		}
		select {
		case l.out <- r:
			return true
		case <-ctx.Done():
			return false
		}
	}}
	done := make(chan struct{})
	go func() {
		defer close(done)
		for sleep(ctx, joinWait) {
			l.mu.Lock()
			join.idle()
			l.mu.Unlock()
		}
	}()
	err = readLines(bufio.NewReaderSize(pipe, 32<<10), func(b []byte) bool {
		l.mu.Lock()
		defer l.mu.Unlock()
		r, key, text, ok := l.parse(b)
		if !ok {
			return true
		}
		got, l.last = true, *r.Pos
		if text == "" {
			return true
		}
		return join.add(text, key, r)
	})
	if ctx.Err() == nil {
		l.mu.Lock()
		join.flush()
		l.mu.Unlock()
	}
	cancel()
	<-done
	werr := cmd.Wait()
	if s := strings.TrimSpace(string(complaint)); s != "" {
		return got, errors.New(s)
	}
	if err == nil || err == io.EOF {
		err = werr
	}
	return got, err
}

type tailBuffer []byte

func (t *tailBuffer) Write(b []byte) (int, error) {
	if len(*t) < 1024 {
		*t = append(*t, b[:min(len(b), 1024)]...)
	}
	return len(b), nil
}

// journalText journal alanını okur: metin olmayan bayt içeren alan sayı dizisi olarak gelir.
func journalText(raw json.RawMessage) string {
	if len(raw) == 0 {
		return ""
	}
	if raw[0] == '"' {
		var s string
		json.Unmarshal(raw, &s)
		return s
	}
	if raw[0] == '[' {
		var n []int
		if json.Unmarshal(raw, &n) == nil {
			b := make([]byte, len(n))
			for i, x := range n {
				b[i] = byte(x)
			}
			return string(b)
		}
		var many []string // aynı alan birkaç kez yazılmış
		if json.Unmarshal(raw, &many) == nil {
			return strings.Join(many, "\n")
		}
	}
	return ""
}

func (l *journalLogs) parse(b []byte) (r *record, key, text string, ok bool) {
	var m map[string]json.RawMessage
	if json.Unmarshal(b, &m) != nil {
		return
	}
	us, err := strconv.ParseInt(journalText(m["__REALTIME_TIMESTAMP"]), 10, 64)
	if err != nil {
		return
	}
	r = &record{Time: us * 1000, Pos: &position{Key: "journal", Cursor: journalText(m["__CURSOR"]), Time: us * 1000}}
	unit := journalText(m["_SYSTEMD_UNIT"])
	if unit == "" {
		unit = journalText(m["_SYSTEMD_USER_UNIT"])
	}
	ident, pid := journalText(m["SYSLOG_IDENTIFIER"]), journalText(m["_PID"])
	if unit == ownUnit || pid == strconv.Itoa(os.Getpid()) {
		return r, "", "", true
	}
	// journald sürücüsünü kullanan konteynerlerin satırları Docker'dan zaten okunuyor
	if l.c.ContainerLogs && len(m["CONTAINER_ID"]) > 0 {
		return r, "", "", true
	}
	name := strings.TrimSuffix(unit, ".service")
	if name == "" || strings.HasPrefix(unit, "session-") || strings.HasPrefix(unit, "user@") || strings.HasPrefix(unit, "init.scope") {
		if name = ident; name == "" {
			name = "system"
		}
	}
	if !l.c.Units.allows(name, "", nil) {
		return r, "", "", true
	}
	text = cleanLine([]byte(journalText(m["MESSAGE"])))
	if text == "" {
		return r, "", "", true
	}
	switch p := journalText(m["PRIORITY"]); p {
	case "0", "1", "2":
		r.Severity = sevFatal
	case "3":
		r.Severity = sevError
	case "4":
		r.Severity = sevWarn
	case "7":
		r.Severity = sevDebug
	}
	res := l.res[name]
	if res == nil {
		if len(l.res) > 2000 {
			clear(l.res)
		}
		res = &resource{append([]kv{str("service.name", name)}, logHost(l.c)...)}
		l.res[name] = res
	}
	r.Res = res
	for _, a := range [][2]string{{"systemd.unit", unit}, {"syslog.identifier", ident}, {"process.pid", pid}, {"code.file.path", journalText(m["CODE_FILE"])}, {"code.line.number", journalText(m["CODE_LINE"])}} {
		if a[1] != "" {
			r.Attrs = append(r.Attrs, str(a[0], a[1]))
		}
	}
	return r, name + "/" + pid, text, true
}
