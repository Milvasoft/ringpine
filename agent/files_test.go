package main

import (
	"context"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"
)

// tailer dosya izleyicisini gerçek zincirle (paketleyici, gönderici, konum) çalıştırır.
func startFiles(t *testing.T, f *fakeServer, data, glob string) func() {
	client, _ := newClient("")
	c := &config{URL: f.URL, DataDir: data, Root: "/", HostName: "h", Files: []fileSource{{Glob: glob}}}
	ctx, cancel := context.WithCancel(context.Background())
	os.MkdirAll(data, 0o700)
	st := openState(data)
	s := newSender(context.Background(), c, client, "logs", 1<<20, false)
	lines := make(chan *record, 16)
	var a, b, d sync.WaitGroup
	a.Add(1)
	b.Add(1)
	d.Add(1)
	go func() { defer a.Done(); (&fileLogs{c: c, st: st, out: lines}).run(ctx) }()
	go func() { defer b.Done(); batchLogs(lines, s, st) }()
	go func() { defer d.Done(); s.run() }()
	var once sync.Once
	stop := func() {
		once.Do(func() {
			cancel()
			a.Wait()
			close(lines)
			b.Wait()
			close(s.jobs)
			d.Wait()
			st.save()
		})
	}
	t.Cleanup(stop)
	return stop
}

func appendTo(t *testing.T, path, text string) {
	t.Helper()
	f, err := os.OpenFile(path, os.O_CREATE|os.O_APPEND|os.O_WRONLY, 0o600)
	if err != nil {
		t.Fatal(err)
	}
	defer f.Close()
	if _, err := f.WriteString(text); err != nil {
		t.Fatal(err)
	}
}

func TestFileRotation(t *testing.T) {
	f, dir := newFakeServer(t), t.TempDir()
	logs, data := filepath.Join(dir, "shop"), filepath.Join(dir, "data")
	os.MkdirAll(logs, 0o700)
	path := filepath.Join(logs, "app.log")
	want := func(n int) {
		t.Helper()
		eventually(t, fmt.Sprintf("line %d", n), func() bool { return len(f.bodies()) >= n })
		for i, b := range f.bodies() {
			if b != fmt.Sprintf("line %d", i+1) {
				t.Fatalf("%q", f.bodies())
			}
		}
		if len(f.bodies()) != n {
			t.Fatalf("%q", f.bodies())
		}
	}
	appendTo(t, path, "old content\n")
	stop := startFiles(t, f, data, filepath.Join(logs, "*.log"))
	time.Sleep(300 * time.Millisecond)
	appendTo(t, path, "line 1\nline 2\nline")
	want(2)
	appendTo(t, path, " 3\n")
	want(3)
	// Yeniden adlandırma, ardından yeni dosya
	if err := os.Rename(path, path+".1"); err != nil {
		t.Fatal(err)
	}
	appendTo(t, path+".1", "line 4\n")
	appendTo(t, path, "line 5\n")
	want(5)
	// Yerinde kısaltma
	os.Truncate(path, 0)
	time.Sleep(1200 * time.Millisecond)
	appendTo(t, path, "line 6\n")
	want(6)
	stop()
	// Ajan kapalıyken yazılan ve döndürülen
	appendTo(t, path, "line 7\n")
	os.Rename(path, filepath.Join(logs, "app.log.2"))
	appendTo(t, path, "line 8\n")
	stop = startFiles(t, f, data, filepath.Join(logs, "*.log"))
	want(8)
	stop()
	startFiles(t, f, data, filepath.Join(logs, "*.log"))
	time.Sleep(1500 * time.Millisecond)
	want(8)
	if g := f.logs[0]; g.Res["service.name"] != "shop" || g.Res["host.name"] != "h" || g.Res["log.file.path"] != path {
		t.Errorf("%v", g.Res)
	}
}

func TestFileTruncatedAndGrown(t *testing.T) {
	path := filepath.Join(t.TempDir(), "a.log")
	var got []string
	l := &fileLogs{c: &config{}}
	tl := &tail{path: path, res: &resource{}, pos: position{Key: "k"}}
	tl.join.emit = func(r *record) bool { got = append(got, r.Body); return true }
	step := func(text string, truncate bool) {
		t.Helper()
		if truncate {
			if err := os.Truncate(path, 0); err != nil {
				t.Fatal(err)
			}
		}
		appendTo(t, path, text)
		if !l.poll(t.Context(), tl) || !tl.join.flush() {
			t.Fatal("stopped")
		}
	}
	step("one\ntwo\n", false)
	// İki yoklama arasında kısalıp eskisinden uzun olan dosya
	step("three\nfour\nfive\n", true)
	step("six", false)
	step(" and more\n", false)
	step("ha", true)
	step("another start\n", true)
	if s := strings.Join(got, ","); s != "one,two,three,four,five,six and more,another start" {
		t.Error(s)
	}
	tl.close()
}

func TestOwnFilesAreSkipped(t *testing.T) {
	l := &fileLogs{c: &config{DataDir: filepath.Join("x", "data"), FilesExclude: []string{"*debug*"}}}
	for p, want := range map[string]bool{filepath.Join("x", "data", "agent.log"): true, filepath.Join("x", "a.log"): false, filepath.Join("x", "debug.log"): true, filepath.Join("x", "a.log.1.gz"): true} {
		if l.skip(p) != want {
			t.Errorf("%s", p)
		}
	}
}

func TestLineTime(t *testing.T) {
	for s, want := range map[string]string{
		"2026-01-02T03:04:05.5Z hello":                                     "2026-01-02T03:04:05.5Z",
		"[2026-01-02 03:04:05,250+02:00] x":                                "2026-01-02T01:04:05.25Z",
		`10.0.0.1 - - [02/Jan/2026:03:04:05 +0100] "GET / HTTP/1.1" 200 5`: "2026-01-02T02:04:05Z",
	} {
		got, ok := lineTime(s)
		if x := time.Unix(0, got).UTC().Format(time.RFC3339Nano); !ok || x != want {
			t.Errorf("%q: %s", s, x)
		}
	}
	for _, s := range []string{"hello", "", "2026", "2999-01-02 03:04:05 x", "1234567890123456789012345"} {
		if _, ok := lineTime(s); ok {
			t.Errorf("%q", s)
		}
	}
	if s, _ := lineTime("2026-01-02 03:04:05 x"); s != time.Date(2026, 1, 2, 3, 4, 5, 0, time.Local).UnixNano() {
		t.Error(strings.TrimSpace(time.Unix(0, s).String()))
	}
}
