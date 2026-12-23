// Package ringpine sends log/slog records in the background. Rules: sdks/SPEC.md
package ringpine

import (
	"bytes"
	"compress/gzip"
	"context"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"log/slog"
	"net/http"
	"os"
	"path/filepath"
	"runtime"
	"runtime/debug"
	"strconv"
	"strings"
	"sync"
	"sync/atomic"
	"time"
)

const (
	prefix   = "RINGPINE"
	maxBytes = 1_000_000
)

// Options describes where logs go and what this application is.
type Options struct {
	URL, Key                      string
	Service, Env, Version, Commit string
	Level                         slog.Leveler // default: slog.LevelInfo
	QueueLimit                    int          // default 10000
	BatchSize                     int          // default 500
	Period                        time.Duration
	CloseTimeout                  time.Duration
	Client                        *http.Client
	// Trace returns the ids of the active span. With OpenTelemetry:
	//   func(ctx context.Context) (string, string) { s := trace.SpanContextFromContext(ctx); return s.TraceID().String(), s.SpanID().String() }
	Trace func(context.Context) (traceID, spanID string)
}

// Handler is a slog.Handler.
type Handler struct {
	s     *sender
	attrs []slog.Attr // already prefixed with their groups
	group string
}

type sender struct {
	o        Options
	common   map[string]any
	queue    chan []byte
	flush    chan chan struct{}
	closing  chan struct{}
	done     chan struct{}
	ctx      context.Context
	abort    context.CancelFunc
	once     sync.Once
	said     sync.Once
	dropped  atomic.Int64
	reported int64
	quiet    bool
}

func or(values ...string) string {
	for _, v := range values {
		if v != "" {
			return v
		}
	}
	return ""
}

// NewHandler starts the background sender. Call Close when the application ends.
func NewHandler(o Options) *Handler {
	if o.QueueLimit <= 0 {
		o.QueueLimit = 10_000
	}
	if o.BatchSize <= 0 {
		o.BatchSize = 500
	}
	if o.Period <= 0 {
		o.Period = 2 * time.Second
	}
	if o.CloseTimeout <= 0 {
		o.CloseTimeout = 5 * time.Second
	}
	if o.Level == nil {
		o.Level = slog.LevelInfo
	}
	if o.Client == nil {
		o.Client = &http.Client{Timeout: 30 * time.Second}
	}
	version, commit := "", ""
	if b, ok := debug.ReadBuildInfo(); ok {
		if v := b.Main.Version; v != "(devel)" {
			version = v
		}
		for _, s := range b.Settings {
			if s.Key == "vcs.revision" {
				commit = s.Value
			}
		}
	}
	host, _ := os.Hostname()
	s := &sender{o: o, common: map[string]any{}, queue: make(chan []byte, o.QueueLimit), flush: make(chan chan struct{}), closing: make(chan struct{}), done: make(chan struct{})}
	s.ctx, s.abort = context.WithCancel(context.Background())
	for k, v := range map[string]string{
		"service": or(o.Service, strings.TrimSuffix(filepath.Base(os.Args[0]), ".exe")), "env": or(o.Env, os.Getenv(prefix+"_ENV")),
		"version": or(o.Version, os.Getenv(prefix+"_VERSION"), version), "commit": or(o.Commit, os.Getenv(prefix+"_COMMIT"), commit), "host": host,
	} {
		if v != "" {
			s.common[k] = v
		}
	}
	go s.loop()
	return &Handler{s: s}
}

// Dropped is the number of lines that were given up.
func (h *Handler) Dropped() int64 { return h.s.dropped.Load() }

// Flush waits until everything queued so far is handled, or the timeout passes.
func (h *Handler) Flush(timeout time.Duration) bool {
	t := time.NewTimer(timeout)
	defer t.Stop()
	c := make(chan struct{})
	select {
	case h.s.flush <- c:
	case <-h.s.done:
		return true
	case <-t.C:
		return false
	}
	select {
	case <-c:
		return true
	case <-t.C:
		return false
	}
}

// Close sends what is left, for at most CloseTimeout.
func (h *Handler) Close() error {
	h.s.once.Do(func() { close(h.s.closing) })
	select {
	case <-h.s.done:
	case <-time.After(h.s.o.CloseTimeout):
		h.s.abort()
		<-h.s.done
	}
	// Lines that nobody will see in the UI, not even as a number.
	h.s.said.Do(func() {
		if n := h.s.dropped.Load() - h.s.reported; n > 0 {
			say(fmt.Sprintf("%d log lines were not delivered before the application closed", n))
		}
	})
	return nil
}

func (h *Handler) Enabled(_ context.Context, l slog.Level) bool { return l >= h.s.o.Level.Level() }

func (h *Handler) WithAttrs(attrs []slog.Attr) slog.Handler {
	c := *h
	c.attrs = append([]slog.Attr{}, h.attrs...)
	for _, a := range attrs {
		c.attrs = append(c.attrs, slog.Attr{Key: h.group + a.Key, Value: a.Value})
	}
	return &c
}

func (h *Handler) WithGroup(name string) slog.Handler {
	if name == "" {
		return h
	}
	c := *h
	c.group += name + "."
	return &c
}

func (h *Handler) Handle(ctx context.Context, r slog.Record) error {
	t := r.Time
	if t.IsZero() {
		t = time.Now()
	}
	e := map[string]any{"@t": t.UTC().Format(time.RFC3339Nano), "@l": level(r.Level), "@m": r.Message}
	for k, v := range h.s.common {
		e[k] = v
	}
	if h.s.o.Trace != nil {
		if tr, sp := h.s.o.Trace(ctx); strings.Trim(tr, "0") != "" {
			e["@tr"], e["@sp"] = tr, sp
		}
	}
	if r.Level >= slog.LevelError && r.PC != 0 {
		f, _ := runtime.CallersFrames([]uintptr{r.PC}).Next()
		e["code.file.path"], e["code.line.number"], e["code.function.name"] = f.File, f.Line, f.Function
	}
	for _, a := range h.attrs {
		put(e, "", a)
	}
	r.Attrs(func(a slog.Attr) bool { put(e, h.group, a); return true })
	b, err := json.Marshal(e)
	if err != nil {
		h.s.dropped.Add(1)
		return err
	}
	h.s.put(append(b, '\n'))
	return nil
}

func put(e map[string]any, group string, a slog.Attr) {
	v := a.Value.Resolve()
	if v.Kind() == slog.KindGroup {
		if a.Key != "" {
			group += a.Key + "."
		}
		for _, x := range v.Group() {
			put(e, group, x)
		}
		return
	}
	if a.Key == "" {
		return
	}
	key := group + a.Key
	switch x := v.Any().(type) {
	case error:
		// Go errors carry no stack; the type and text still tell different failures apart.
		if _, taken := e["@x"]; !taken {
			e["@x"], e["exception.type"] = x.Error(), fmt.Sprintf("%T", x)
			return
		}
		e[key] = x.Error()
	case time.Duration:
		e[key] = x.String()
	case time.Time:
		e[key] = x.UTC().Format(time.RFC3339Nano)
	case float64:
		if x != x || x > 1e308 || x < -1e308 {
			e[key] = fmt.Sprint(x)
		} else {
			e[key] = x
		}
	case json.Marshaler:
		e[key] = x
	case fmt.Stringer:
		e[key] = x.String()
	default:
		if _, err := json.Marshal(x); err != nil {
			e[key] = fmt.Sprintf("%+v", x)
		} else {
			e[key] = x
		}
	}
}

func level(l slog.Level) string {
	switch {
	case l < slog.LevelDebug:
		return "trace"
	case l < slog.LevelInfo:
		return "debug"
	case l < slog.LevelWarn:
		return "info"
	case l < slog.LevelError:
		return "warn"
	case l < slog.LevelError+4:
		return "error"
	}
	return "fatal"
}

func (s *sender) isClosing() bool {
	select {
	case <-s.closing:
		return true
	default:
		return false
	}
}

func (s *sender) put(line []byte) {
	if s.isClosing() {
		return
	}
	select {
	case s.queue <- line:
	default:
		s.dropped.Add(1)
	}
}

func (s *sender) loop() {
	defer close(s.done)
	defer s.abort()
	var batch [][]byte
	size := 0
	var timer <-chan time.Time
	send := func() {
		if len(batch) > 0 {
			s.deliver(batch)
		}
		batch, size, timer = nil, 0, nil
		if n := s.dropped.Load() - s.reported; n > 0 && s.ctx.Err() == nil && !s.quiet && !s.isClosing() { // while closing, Close says it
			s.reported += n
			e := map[string]any{"@t": time.Now().UTC().Format(time.RFC3339Nano), "@l": "warn", "@m": strconv.FormatInt(n, 10) + " log lines were dropped before they could be sent", "Dropped": n, "logger": strings.ToLower(prefix)}
			for k, v := range s.common {
				e[k] = v
			}
			b, _ := json.Marshal(e)
			b = append(b, '\n')
			// Straight into the next batch: the queue may still be full.
			batch, size, timer = [][]byte{b}, len(b), time.After(s.o.Period)
		}
	}
	add := func(l []byte) {
		batch = append(batch, l)
		size += len(l)
		if len(batch) >= s.o.BatchSize || size >= maxBytes {
			send()
		} else if timer == nil {
			timer = time.After(s.o.Period)
		}
	}
	drain := func() {
		for {
			select {
			case l := <-s.queue:
				add(l)
			default:
				send()
				return
			}
		}
	}
	for {
		select {
		case l := <-s.queue:
			add(l)
		case <-timer:
			send()
		case c := <-s.flush:
			drain()
			close(c)
		case <-s.closing:
			drain()
			return
		}
	}
}

func (s *sender) deliver(lines [][]byte) {
	var body bytes.Buffer
	z, _ := gzip.NewWriterLevel(&body, gzip.BestSpeed)
	for _, l := range lines {
		z.Write(l)
	}
	z.Close()
	var id [16]byte // the server drops a second copy of the same batch
	rand.Read(id[:])
	wait := 500 * time.Millisecond
	for s.ctx.Err() == nil {
		pause := wait
		req, err := http.NewRequestWithContext(s.ctx, http.MethodPost, strings.TrimRight(s.o.URL, "/")+"/ingest", bytes.NewReader(body.Bytes()))
		if err != nil {
			s.dropped.Add(int64(len(lines)))
			s.complain(err.Error())
			return
		}
		req.Header.Set("Content-Type", "application/vnd.serilog.clef")
		req.Header.Set("Content-Encoding", "gzip")
		req.Header.Set("X-Api-Key", s.o.Key)
		req.Header.Set("X-Batch-Id", hex.EncodeToString(id[:]))
		r, err := s.o.Client.Do(req)
		if err != nil {
			if s.ctx.Err() != nil {
				break
			}
			s.complain("cannot reach " + s.o.URL + ": " + err.Error() + "; will keep trying")
		} else {
			text, _ := io.ReadAll(io.LimitReader(r.Body, 500))
			io.Copy(io.Discard, r.Body)
			r.Body.Close()
			c := r.StatusCode
			switch {
			case c < 300:
				s.quiet = false
				return
			case c == http.StatusRequestEntityTooLarge && len(lines) > 1:
				s.deliver(lines[:len(lines)/2])
				s.deliver(lines[len(lines)/2:])
				return
			case c >= 400 && c < 500 && c != http.StatusRequestTimeout && c != http.StatusTooManyRequests:
				s.dropped.Add(int64(len(lines)))
				s.complain(fmt.Sprintf("the server refused %d log lines: %d %s", len(lines), c, text))
				return
			}
			if sec, err := strconv.Atoi(r.Header.Get("Retry-After")); err == nil && sec > 0 {
				pause = time.Duration(sec) * time.Second
			}
			s.complain(fmt.Sprintf("server answered %d; will keep trying", c))
		}
		closing := s.closing
		select {
		case <-s.closing: // only a few seconds are left: try more often
			closing = nil
			pause = min(pause, 500*time.Millisecond)
		default:
		}
		select {
		case <-time.After(pause):
		case <-closing:
		case <-s.ctx.Done():
		}
		wait = min(wait*2, 30*time.Second)
	}
	s.dropped.Add(int64(len(lines)))
}

func (s *sender) complain(text string) {
	if !s.quiet {
		s.quiet = true
		say(text)
	}
}

func say(text string) { fmt.Fprintf(os.Stderr, "[%s] %s\n", strings.ToLower(prefix), text) }
