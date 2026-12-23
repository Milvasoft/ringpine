package main

import (
	"context"
	"fmt"
	"net/http"
	"os"
	"path/filepath"
	"strings"
	"sync"
	"testing"
	"time"
)

func startSender(t *testing.T, url, dir string, limit int64, dropOld bool) (*sender, func()) {
	client, err := newClient("")
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(context.Background())
	s := newSender(ctx, &config{URL: url, Key: "k", DataDir: dir}, client, "logs", limit, dropOld)
	var wg sync.WaitGroup
	wg.Add(1)
	go func() { defer wg.Done(); s.run() }()
	var once sync.Once
	stop := func() { once.Do(func() { close(s.stop); close(s.jobs); wg.Wait(); cancel() }) }
	t.Cleanup(stop)
	return s, stop
}

func logBody(text string) []byte {
	return encodeLogs([]*record{{Time: 1, Severity: sevInfo, Body: text, Res: &resource{[]kv{str("service.name", "x")}}}})
}

func put(s *sender, text string) bool {
	done := make(chan bool, 1)
	s.jobs <- job{logBody(text), done}
	return <-done
}

func queued(dir string) int {
	f, _ := filepath.Glob(filepath.Join(dir, "queue", "logs", "*.gz"))
	return len(f)
}

func TestDiskBuffer(t *testing.T) {
	f, dir := newFakeServer(t), t.TempDir()
	f.set(func(http.ResponseWriter, *http.Request) int { return 503 })
	s, stop := startSender(t, f.URL, dir, 1<<20, false)
	for i := range 5 {
		if !put(s, fmt.Sprint("line ", i)) {
			t.Fatal("not taken")
		}
	}
	stop()
	if queued(dir) != 5 || len(f.bodies()) != 0 {
		t.Fatalf("%d on disk", queued(dir))
	}
	// Yeni süreç diskte kalanı sırayla gönderir, sonra yeni geleni
	f.set(nil)
	s, _ = startSender(t, f.URL, dir, 1<<20, false)
	eventually(t, "stored batches", func() bool { return len(f.bodies()) == 5 })
	put(s, "line 5")
	eventually(t, "new batch", func() bool { return len(f.bodies()) == 6 && queued(dir) == 0 })
	if got := strings.Join(f.bodies(), ","); got != "line 0,line 1,line 2,line 3,line 4,line 5" {
		t.Error(got)
	}
	seen := map[string]bool{}
	for _, id := range f.ids {
		if id == "" || seen[id] {
			t.Errorf("batch id %q", id)
		}
		seen[id] = true
	}
}

func TestFullBuffer(t *testing.T) {
	f := newFakeServer(t)
	f.set(func(http.ResponseWriter, *http.Request) int { return 503 })
	// Metrikte en eski silinir, sınır aşılmaz
	dir := t.TempDir()
	s, stop := startSender(t, f.URL, dir, 500, true)
	for i := range 10 {
		put(s, fmt.Sprint("m", i))
	}
	stop()
	var size int64
	files, _ := filepath.Glob(filepath.Join(dir, "queue", "logs", "*.gz"))
	for _, x := range files {
		i, _ := os.Stat(x)
		size += i.Size()
	}
	if size > 500 || len(files) == 0 || len(files) == 10 {
		t.Errorf("%d files, %d bytes", len(files), size)
	}
	// Logda gönderen bekletilir ve sunucu gelince hiçbiri eksik olmaz
	dir = t.TempDir()
	s, _ = startSender(t, f.URL, dir, 300, false)
	taken := make(chan int, 20)
	go func() {
		for i := range 8 {
			put(s, fmt.Sprint("l", i))
			taken <- i
		}
	}()
	eventually(t, "the first line on disk", func() bool { return len(taken) > 0 })
	time.Sleep(500 * time.Millisecond)
	if n := len(taken); n == 8 {
		t.Errorf("%d taken while the buffer was full", n)
	}
	f.set(nil)
	eventually(t, "all lines", func() bool { return len(f.bodies()) == 8 })
	if got := strings.Join(f.bodies(), ","); got != "l0,l1,l2,l3,l4,l5,l6,l7" {
		t.Error(got)
	}
}

func TestRetries(t *testing.T) {
	f := newFakeServer(t)
	n := 0
	f.set(func(w http.ResponseWriter, r *http.Request) int {
		if r.Header.Get("X-Api-Key") != "k" {
			return 401
		}
		if n++; n == 1 {
			w.Header().Set("Retry-After", "2")
			return 429
		}
		return 200
	})
	s, _ := startSender(t, f.URL, t.TempDir(), 1<<20, false)
	put(s, "a")
	eventually(t, "the retry", func() bool { return len(f.bodies()) == 1 })
	if d := f.calls[1].Sub(f.calls[0]); d < 1900*time.Millisecond {
		t.Errorf("came back after %s", d)
	}
	// Bozuk paket yeniden denenmez ve arkasındakileri tutmaz
	f.set(func(http.ResponseWriter, *http.Request) int { return 400 })
	put(s, "bad")
	f.set(nil)
	put(s, "b")
	eventually(t, "the next batch", func() bool { return strings.Join(f.bodies(), ",") == "a,b" })

	now := time.Date(2026, 1, 2, 3, 4, 5, 0, time.UTC)
	for h, want := range map[string]time.Duration{"": 0, "7": 7 * time.Second, "-3": 0, "999999": time.Hour, "Fri, 02 Jan 2026 03:04:35 GMT": 30 * time.Second, "x": 0} {
		if got := retryAfter(h, now); got != want {
			t.Errorf("%q: %s", h, got)
		}
	}
	for i := 1; i < 50; i++ {
		if d := backoff(i); d < 700*time.Millisecond || d > 38*time.Second {
			t.Errorf("%d: %s", i, d)
		}
	}
}

// Kota yanıtı uzun bekleme ister; metrikler yine de makineyi kapalı göstermeyecek sıklıkta denenir.
func TestLongWaitForMetrics(t *testing.T) {
	f := newFakeServer(t)
	f.set(func(w http.ResponseWriter, _ *http.Request) int { w.Header().Set("Retry-After", "3000"); return 429 })
	client, _ := newClient("")
	for name, most := range map[string]time.Duration{"metrics": time.Minute, "logs": time.Hour} {
		s := newSender(t.Context(), &config{URL: f.URL}, client, name, 1<<20, true)
		s.try("id", s.compress(nil))
		if d := time.Until(s.next); d > most || d < most/2 {
			t.Errorf("%s waits %s", name, d)
		}
	}
}

func TestChecksCertificates(t *testing.T) {
	srv := newTLSServer(t)
	client, _ := newClient("")
	if v := post(t.Context(), client, srv.URL, "", "", nil); v.err == nil || !strings.Contains(v.err.Error(), "certificate") {
		t.Errorf("an unknown certificate was accepted: %v", v.err)
	}
	ca := filepath.Join(t.TempDir(), "ca.pem")
	os.WriteFile(ca, srv.pem, 0o600)
	client, err := newClient(ca)
	if err != nil {
		t.Fatal(err)
	}
	if v := post(t.Context(), client, srv.URL, "", "", nil); !v.ok {
		t.Error(v.err)
	}
	os.WriteFile(ca, []byte("nothing"), 0o600)
	if _, err := newClient(ca); err == nil {
		t.Error("a file without certificates was accepted")
	}
}
