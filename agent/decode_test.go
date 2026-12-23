package main

import (
	"bytes"
	"compress/gzip"
	"encoding/binary"
	"encoding/pem"
	"io"
	"log"
	"math"
	"net/http"
	"net/http/httptest"
	"sync"
	"testing"
	"time"
)

// Sınama için küçük bir OTLP okuyucusu: alan numarası → değerler.
type message map[int][]any

func decode(t testing.TB, b []byte) message {
	t.Helper()
	m := message{}
	for len(b) > 0 {
		tag, n := binary.Uvarint(b)
		if n <= 0 {
			t.Fatal("bad tag")
		}
		b = b[n:]
		f := int(tag >> 3)
		switch tag & 7 {
		case 0:
			v, n := binary.Uvarint(b)
			m[f], b = append(m[f], v), b[n:]
		case 1:
			m[f], b = append(m[f], binary.LittleEndian.Uint64(b)), b[8:]
		case 2:
			l, n := binary.Uvarint(b)
			b = b[n:]
			if uint64(len(b)) < l {
				t.Fatal("bad length")
			}
			m[f], b = append(m[f], b[:l]), b[l:]
		default:
			t.Fatalf("wire type %d", tag&7)
		}
	}
	return m
}

func (m message) sub(t testing.TB, f int) (out []message) {
	for _, x := range m[f] {
		out = append(out, decode(t, x.([]byte)))
	}
	return
}

func (m message) text(f int) string {
	if len(m[f]) == 0 {
		return ""
	}
	return string(m[f][0].([]byte))
}

func attrs(t testing.TB, all []message) map[string]any {
	out := map[string]any{}
	for _, a := range all {
		v := a.sub(t, 2)[0]
		switch {
		case v[1] != nil:
			out[a.text(1)] = v.text(1)
		case v[2] != nil:
			out[a.text(1)] = v[2][0].(uint64) == 1
		case v[3] != nil:
			out[a.text(1)] = int64(v[3][0].(uint64))
		case v[4] != nil:
			out[a.text(1)] = math.Float64frombits(v[4][0].(uint64))
		}
	}
	return out
}

type gotLog struct {
	Body     string
	Severity int
	Time     int64
	Attrs    map[string]any
	Res      map[string]any
	Trace    []byte
}

func decodeLogs(t testing.TB, b []byte) (out []gotLog) {
	for _, rl := range decode(t, b).sub(t, 1) {
		res := attrs(t, rl.sub(t, 1)[0].sub(t, 1))
		for _, sl := range rl.sub(t, 2) {
			for _, r := range sl.sub(t, 2) {
				g := gotLog{Body: r.sub(t, 5)[0].text(1), Severity: int(r[2][0].(uint64)), Time: int64(r[1][0].(uint64)), Attrs: attrs(t, r.sub(t, 6)), Res: res}
				if len(r[9]) > 0 {
					g.Trace = r[9][0].([]byte)
				}
				out = append(out, g)
			}
		}
	}
	return
}

// fakeServer Ringpine'ın yerine geçer; answer 200'den başkasını döndürürse paket kabul edilmemiş sayılır.
type fakeServer struct {
	*httptest.Server
	mu     sync.Mutex
	logs   []gotLog
	ids    []string
	calls  []time.Time
	answer func(w http.ResponseWriter, r *http.Request) int
}

func newFakeServer(t testing.TB) *fakeServer {
	f := &fakeServer{}
	f.Server = httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		b, _ := io.ReadAll(r.Body)
		f.mu.Lock()
		defer f.mu.Unlock()
		f.calls = append(f.calls, time.Now())
		if f.answer != nil {
			if code := f.answer(w, r); code != 200 {
				w.WriteHeader(code)
				return
			}
		}
		z, err := gzip.NewReader(bytes.NewReader(b))
		if err != nil {
			w.WriteHeader(400)
			return
		}
		raw, _ := io.ReadAll(z)
		if r.URL.Path == "/v1/logs" {
			f.logs = append(f.logs, decodeLogs(t, raw)...)
			f.ids = append(f.ids, r.Header.Get("X-Batch-Id"))
		}
	}))
	t.Cleanup(f.Close)
	return f
}

func (f *fakeServer) set(a func(http.ResponseWriter, *http.Request) int) {
	f.mu.Lock()
	f.answer = a
	f.mu.Unlock()
}

func (f *fakeServer) bodies() (out []string) {
	f.mu.Lock()
	defer f.mu.Unlock()
	for _, l := range f.logs {
		out = append(out, l.Body)
	}
	return
}

func eventually(t testing.TB, what string, ok func() bool) {
	t.Helper()
	for end := time.Now().Add(15 * time.Second); time.Now().Before(end); time.Sleep(20 * time.Millisecond) {
		if ok() {
			return
		}
	}
	t.Fatalf("not in time: %s", what)
}

type tlsServer struct {
	*httptest.Server
	pem []byte
}

func newTLSServer(t testing.TB) tlsServer {
	s := httptest.NewUnstartedServer(http.HandlerFunc(func(http.ResponseWriter, *http.Request) {}))
	s.Config.ErrorLog = log.New(io.Discard, "", 0)
	s.StartTLS()
	t.Cleanup(s.Close)
	return tlsServer{s, pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: s.Certificate().Raw})}
}
