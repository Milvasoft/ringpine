package main

import (
	"bytes"
	"context"
	"encoding/binary"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"strconv"
	"strings"
	"sync"
	"testing"
	"time"
)

type fakeLine struct {
	at     int64
	stream int
	text   string
}

// fakeDocker konteyner listesini, ayrıntıyı, ölçümleri ve logları Docker gibi verir; "since" süzgeci saniyeye yuvarlar (Podman gibi).
type fakeDocker struct {
	*httptest.Server
	mu     sync.Mutex
	list   []map[string]any
	lines  map[string][]fakeLine
	tty    bool
	cut    int // artınca açık akışlar kopar
	cpu    uint64
	noLogs bool
	posts  int
}

func frame(stream int, text string) []byte {
	b := make([]byte, 8, 8+len(text))
	b[0] = byte(stream)
	binary.BigEndian.PutUint32(b[4:], uint32(len(text)))
	return append(b, text...)
}

func newFakeDocker(t testing.TB) *fakeDocker {
	f := &fakeDocker{lines: map[string][]fakeLine{}}
	f.Server = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		f.mu.Lock()
		defer f.mu.Unlock()
		if r.Method != "GET" {
			f.posts++
		}
		p := strings.Split(strings.Trim(r.URL.Path, "/"), "/")
		switch {
		case r.URL.Path == "/containers/json":
			json.NewEncoder(w).Encode(f.list)
		case r.URL.Path == "/events":
			w.WriteHeader(403)
		case r.URL.Path == "/info":
			w.Write([]byte(`{"Name":"docker-host"}`))
		case p[len(p)-1] == "json":
			fmt.Fprintf(w, `{"State":{"Status":"running","StartedAt":%q,"Health":{"Status":"healthy"}},"RestartCount":2,"Config":{"Tty":%t,"Hostname":"shop-1"}}`, time.Now().Add(-time.Minute).Format(time.RFC3339Nano), f.tty)
		case p[len(p)-1] == "stats":
			if r.URL.Query().Get("one-shot") != "true" || r.URL.Query().Get("stream") != "false" {
				w.WriteHeader(400)
				return
			}
			f.cpu += 500e6
			fmt.Fprintf(w, `{"read":%q,"num_procs":0,"cpu_stats":{"cpu_usage":{"total_usage":%d},"system_cpu_usage":9},"memory_stats":{"usage":1000,"limit":4000,"stats":{"inactive_file":300,"x":1}},"networks":{"eth0":{"rx_bytes":5,"tx_bytes":6},"eth1":{"rx_bytes":1,"tx_bytes":1}}}`, time.Unix(int64(1000+f.cpu/500e6), 0).UTC().Format(time.RFC3339Nano), f.cpu)
		case p[len(p)-1] == "logs":
			if f.noLogs {
				w.WriteHeader(501)
				return
			}
			q := r.URL.Query()
			since, _ := strconv.ParseFloat(q.Get("since"), 64)
			i, cut := 0, f.cut
			for {
				for ; i < len(f.lines[p[1]]); i++ {
					l := f.lines[p[1]][i]
					if l.at < int64(since)*1e9 {
						continue
					}
					stamp := time.Unix(0, l.at).UTC().Format("2006-01-02T15:04:05.000000000Z07:00") + " "
					if f.tty {
						fmt.Fprintf(w, "%s%s\r\n", stamp, l.text)
						continue
					}
					// Docker uzun satırı 16 KB'lik çerçevelere böler ve damgayı her birinde yineler
					text := l.text + "\n"
					for len(text) > 16384 {
						w.Write(frame(l.stream, stamp+text[:16384]))
						text = text[16384:]
					}
					w.Write(frame(l.stream, stamp+text))
				}
				w.(http.Flusher).Flush()
				if q.Get("follow") != "true" || f.cut != cut {
					return
				}
				f.mu.Unlock()
				select {
				case <-r.Context().Done():
					f.mu.Lock()
					return
				case <-time.After(10 * time.Millisecond):
				}
				f.mu.Lock()
			}
		default:
			w.WriteHeader(404)
		}
	}))
	t.Cleanup(func() { f.CloseClientConnections(); f.Close() })
	return f
}

func (f *fakeDocker) add(id, name, state string, labels map[string]string) {
	f.list = append(f.list, map[string]any{"Id": id, "Names": []string{"/" + name}, "Image": "img:1", "State": state, "Status": "Up", "Labels": labels})
}

func (f *fakeDocker) write(id string, stream int, at int64, text string) {
	f.mu.Lock()
	f.lines[id] = append(f.lines[id], fakeLine{at, stream, text})
	f.mu.Unlock()
}

func startContainers(t *testing.T, f *fakeServer, dk *fakeDocker, data string) func() {
	client, _ := newClient("")
	c := &config{URL: f.URL, DataDir: data, HostName: "h"}
	d, err := newDocker(dk.URL)
	if err != nil {
		t.Fatal(err)
	}
	ctx, cancel := context.WithCancel(context.Background())
	st := openState(data)
	s := newSender(context.Background(), c, client, "logs", 1<<20, false)
	lines := make(chan *record, 16)
	var a, b, e sync.WaitGroup
	a.Add(1)
	b.Add(1)
	e.Add(1)
	go func() {
		defer a.Done()
		(&containerLogs{d: d, st: st, host: logHost(c), out: lines}).run(ctx)
	}()
	go func() { defer b.Done(); batchLogs(lines, s, st) }()
	go func() { defer e.Done(); s.run() }()
	var once sync.Once
	stop := func() {
		once.Do(func() {
			cancel()
			a.Wait()
			close(lines)
			b.Wait()
			close(s.jobs)
			e.Wait()
			st.save()
		})
	}
	t.Cleanup(stop)
	return stop
}

func TestContainerLogsResume(t *testing.T) {
	for _, tty := range []bool{false, true} {
		f, dk, data := newFakeServer(t), newFakeDocker(t), t.TempDir()
		dk.tty = tty
		id, own := strings.Repeat("a", 64), strings.Repeat("b", 64)
		dk.add(id, "shop-web-1", "running", map[string]string{"com.docker.compose.service": "web"})
		dk.add(own, "agent", "running", map[string]string{agentLabel: "true"})
		now := time.Now().UnixNano()
		dk.write(own, 1, now, "agent output")
		dk.write(id, 1, now-int64(time.Hour), "before the agent")
		n, same := 0, now
		var want []string
		next := func(step int64) {
			n++
			same += step
			text := fmt.Sprint("line ", n)
			want = append(want, text)
			stream := 1
			if !tty && n%3 == 0 {
				stream = 2
			}
			dk.write(id, stream, same, text)
		}
		stop := startContainers(t, f, dk, data)
		time.Sleep(100 * time.Millisecond)
		same = time.Now().UnixNano()
		for range 10 {
			next(1000)
		}
		next(0) // aynı damgalı satırlar da ne eksilir ne yinelenir
		next(0)
		all := func(what string) {
			t.Helper()
			eventually(t, what, func() bool { return len(f.bodies()) >= n })
			got := map[string]int{}
			for _, b := range f.bodies() {
				got[b]++
			}
			for _, w := range want {
				if got[w] != 1 {
					t.Fatalf("%s: %q came %d times: %q", what, w, got[w], f.bodies())
				}
			}
			if len(got) != len(want) {
				t.Fatalf("%s: %q", what, f.bodies())
			}
		}
		all("first lines")
		// Bağlantı koptu
		dk.mu.Lock()
		dk.cut++
		dk.mu.Unlock()
		next(0)
		next(5)
		all("after a cut")
		// Ajan durup yeniden başladı
		stop()
		next(0)
		next(7)
		stop = startContainers(t, f, dk, data)
		all("after a restart")
		stop()
		stop = startContainers(t, f, dk, data)
		time.Sleep(500 * time.Millisecond)
		all("after an idle restart")
		stop()
		g := f.logs[0]
		if g.Res["service.name"] != "web" || g.Res["container.name"] != "shop-web-1" || g.Res["container.id"] != id[:12] || g.Res["host.name"] != "h" || g.Attrs["log.iostream"] != "stdout" {
			t.Errorf("%+v", g)
		}
		if dk.posts > 0 {
			t.Error("the agent used something else than GET")
		}
	}
}

func TestStoppedContainerIsReadOnce(t *testing.T) {
	f, dk := newFakeServer(t), newFakeDocker(t)
	id := strings.Repeat("c", 64)
	dk.add(id, "job", "exited", nil)
	dk.write(id, 1, time.Now().Add(time.Second).UnixNano(), "result")
	startContainers(t, f, dk, t.TempDir())
	eventually(t, "the last line", func() bool { return len(f.bodies()) > 0 })
	time.Sleep(500 * time.Millisecond)
	if len(f.bodies()) != 1 {
		t.Errorf("%q", f.bodies())
	}
}

func TestFrames(t *testing.T) {
	type got struct {
		stream int
		text   string
		at     int64
	}
	read := func(b []byte) (out []got, err error) {
		err = readFrames(bytes.NewReader(b), func(s int, b []byte, at int64) bool {
			out = append(out, got{s, strings.TrimSuffix(string(b), "\n"), at})
			return true
		})
		return
	}
	stamp, at := "2026-01-02T03:04:05.000000001Z ", time.Date(2026, 1, 2, 3, 4, 5, 1, time.UTC).UnixNano()
	long := strings.Repeat("x", 16384)
	var b []byte
	b = append(b, frame(1, stamp+long)...)
	b = append(b, frame(2, stamp+"other stream\n")...)
	b = append(b, frame(1, stamp+long)...) // sürüme göre damga yinelenir
	b = append(b, frame(1, "end\n")...)    // veya yinelenmez
	b = append(b, frame(1, stamp+"two\n"+stamp+"in one\n")...)
	b = append(b, frame(1, stamp+"\n")...)
	b = append(b, frame(1, stamp+strings.Repeat("y", maxLine*2)+"\n")...)
	b = append(b, frame(1, stamp+"last\n")...)
	out, _ := read(b)
	if len(out) != 7 || out[0].text != "other stream" || out[0].stream != 1 || out[1].text != long+long+"end" || out[2].text != "two" || out[3].text != "in one" || out[4].text != "" || len(out[5].text) > maxLine+64 || out[6].text != "last" {
		for _, x := range out {
			t.Errorf("%d %d %.40q", x.stream, len(x.text), x.text)
		}
	}
	for _, x := range out {
		if x.at != at {
			t.Errorf("time %d", x.at)
		}
	}
	// Kopan akıştaki yarım satır sayılmaz: yeniden bağlanınca bütün gelir
	if out, err := read(append(frame(1, stamp+"half"), 1, 0, 0)); len(out) != 0 || err == nil {
		t.Errorf("%v %v", out, err)
	}
	if _, err := read([]byte("2026-01-02 plain text instead of frames")); err == nil {
		t.Error("plain text was read as frames")
	}
	if _, err := read(frame(3, "driver failed")); err == nil || !strings.Contains(err.Error(), "driver failed") {
		t.Error(err)
	}
}

func FuzzFrames(f *testing.F) {
	f.Add(frame(1, "2026-01-02T03:04:05Z x\n"))
	f.Fuzz(func(t *testing.T, b []byte) {
		readFrames(bytes.NewReader(b), func(int, []byte, int64) bool { return true })
	})
}

func TestContainerMetrics(t *testing.T) {
	dk := newFakeDocker(t)
	dk.add(strings.Repeat("a", 64), "web", "running", nil)
	dk.add(strings.Repeat("b", 64), "old", "exited", nil)
	dk.add(strings.Repeat("c", 64), "skip-me", "running", nil)
	d, _ := newDocker(strings.Replace(dk.URL, "http://", "tcp://", 1))
	m := &containerMetrics{d: d, f: newFilter("", "skip-*"), last: map[string]cpuSample{}}
	m.collect(t.Context(), nil)
	all := m.collect(t.Context(), []kv{str("service.name", "host"), str("host.name", "h")})
	if len(all) != 2 {
		t.Fatalf("%+v", all)
	}
	v := map[string]point{}
	for _, x := range all[0].Metrics {
		v[x.Name] = x.Points[0]
	}
	if v["container.cpu.utilization"].Value != 0.5 || v["container.memory.usage"].Value != 700 || v["container.memory.limit"].Value != 4000 || v["container.network.io"].Value != 6 || v["container.restarts"].Value != 2 || v["container.state"].Value != 1 || v["container.state"].Attrs[1].Val != "healthy" || v["container.uptime"].Value < 59 {
		t.Errorf("%+v", v)
	}
	if all[1].Metrics[len(all[1].Metrics)-1].Points[0].Value != 0 {
		t.Errorf("%+v", all[1])
	}
	if a := all[0].Attrs; a[len(a)-1] != str("container.hostname", "shop-1") {
		t.Errorf("%+v", a)
	}
	if all[0].Attrs[0].Val != "web" {
		t.Errorf("%+v", all[0].Attrs)
	}
}
