package main

import (
	"bytes"
	"compress/gzip"
	"context"
	"crypto/rand"
	"crypto/tls"
	"crypto/x509"
	"encoding/hex"
	"errors"
	"fmt"
	"io"
	"math"
	mrand "math/rand/v2"
	"net/http"
	neturl "net/url"
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"time"
)

// newClient sertifikayı her zaman doğrular; kapatma ayarı bilerek yoktur, bunun yerine CA dosyası verilir.
func newClient(caFile string) (*http.Client, error) {
	t := &http.Transport{Proxy: http.ProxyFromEnvironment, MaxIdleConnsPerHost: 2, IdleConnTimeout: 90 * time.Second, TLSHandshakeTimeout: 10 * time.Second, ResponseHeaderTimeout: 30 * time.Second, DisableCompression: true, ForceAttemptHTTP2: true, WriteBufferSize: 16 << 10}
	if caFile != "" {
		pem, err := os.ReadFile(caFile)
		if err != nil {
			return nil, fmt.Errorf("RINGPINE_CA_FILE: %w", err)
		}
		pool, err := x509.SystemCertPool()
		if err != nil {
			pool = x509.NewCertPool()
		}
		if !pool.AppendCertsFromPEM(pem) {
			return nil, errors.New("RINGPINE_CA_FILE holds no certificate in PEM form")
		}
		t.TLSClientConfig = &tls.Config{RootCAs: pool, MinVersion: tls.VersionTLS12}
	}
	return &http.Client{Transport: t, Timeout: 45 * time.Second, CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }}, nil
}

type verdict struct {
	ok, drop bool
	wait     time.Duration // sunucunun istediği bekleme
	err      error
}

func post(ctx context.Context, client *http.Client, url, key, id string, gz []byte) verdict {
	req, err := http.NewRequestWithContext(ctx, "POST", url, bytes.NewReader(gz))
	if err != nil {
		return verdict{err: err}
	}
	req.Header.Set("Content-Type", "application/x-protobuf")
	req.Header.Set("Content-Encoding", "gzip")
	req.Header.Set("User-Agent", "ringpine-agent/"+version)
	if key != "" {
		req.Header.Set("X-Api-Key", key)
	}
	if id != "" {
		// Yanıtı kaybolan istek yeniden gidince sunucu ikinci kez yazmaz
		req.Header.Set("X-Batch-Id", id)
	}
	res, err := client.Do(req)
	if err != nil {
		// Dıştaki hata adresi, onunla birlikte kullanıcı adını da yazar
		if u, ok := errors.AsType[*neturl.Error](err); ok {
			err = u.Err
		}
		return verdict{err: err}
	}
	defer res.Body.Close()
	text, _ := io.ReadAll(io.LimitReader(res.Body, 512))
	io.Copy(io.Discard, io.LimitReader(res.Body, 64<<10))
	if res.StatusCode/100 == 2 {
		return verdict{ok: true}
	}
	v := verdict{err: fmt.Errorf("the server answered %d %s", res.StatusCode, strings.TrimSpace(string(text)))}
	switch {
	case res.StatusCode == 400 || res.StatusCode == 413 || res.StatusCode == 415 || res.StatusCode == 422:
		v.drop = true
	case res.StatusCode/100 == 3:
		v.err = fmt.Errorf("the server redirects to %q: set RINGPINE_URL to that address", res.Header.Get("Location"))
	}
	v.wait = retryAfter(res.Header.Get("Retry-After"), time.Now())
	return v
}

func retryAfter(h string, now time.Time) time.Duration {
	var d time.Duration
	if n, err := strconv.Atoi(strings.TrimSpace(h)); err == nil {
		d = time.Duration(min(n, 3600)) * time.Second
	} else if t, err := http.ParseTime(h); err == nil {
		d = t.Sub(now)
	}
	return max(0, min(d, time.Hour))
}

type job struct {
	body []byte
	done chan bool // true: teslim edildi veya diske yazıldı; nil olabilir
}

type stored struct {
	name string
	size int64
}

// sender tek bir uca (logs veya metrics) gönderir. Her şey tek goroutine'dedir: önce doğrudan dener,
// olmazsa diske yazar ve eskiden yeniye boşaltır. Disk dolunca metriklerin en eskisi silinir,
// loglar ise bekletilir; kaynakları (Docker, journal, dosya) onları zaten saklar.
type sender struct {
	name, url, key string
	client         *http.Client
	dir            string
	limit, used    int64
	patience       time.Duration // sunucunun istediği beklemenin üst sınırı
	dropOld        bool
	jobs           chan job
	stop           chan struct{} // kapanış başladı: artık bekleme
	ctx            context.Context

	files   []stored
	fails   int
	next    time.Time
	down    bool
	zip     *gzip.Writer
	dropped int
}

func newSender(ctx context.Context, c *config, client *http.Client, name string, limit int64, dropOld bool) *sender {
	s := &sender{name: name, url: c.URL + "/v1/" + name, key: c.Key, client: client, limit: limit, dropOld: dropOld, patience: time.Hour, jobs: make(chan job, 4), stop: make(chan struct{}), ctx: ctx}
	if name == "metrics" {
		// Kota dolunca sunucu uzun bekleme isteyebilir; ama 90 saniye susan makine kapalı görünürdü
		s.patience = time.Minute
	}
	s.zip = newZip()
	if c.DataDir != "" {
		dir := filepath.Join(c.DataDir, "queue", name)
		if err := os.MkdirAll(dir, 0o700); err != nil {
			logf("no disk buffer: %v", err)
			return s
		}
		s.dir = dir
		entries, _ := os.ReadDir(dir)
		for _, e := range entries {
			if i, err := e.Info(); err == nil && strings.HasSuffix(e.Name(), ".gz") {
				s.files = append(s.files, stored{e.Name(), i.Size()})
				s.used += i.Size()
			} else {
				os.Remove(filepath.Join(dir, e.Name())) // yarım kalmış yazma
			}
		}
		sort.Slice(s.files, func(i, j int) bool { return s.files[i].name < s.files[j].name })
	}
	return s
}

func (s *sender) run() {
	timer := time.NewTimer(time.Hour)
	defer timer.Stop()
	jobs := s.jobs
	var waiting *job
	var waitingID string
	var waitingGz []byte
	for {
		if waiting != nil && (len(s.files) == 0 && s.due() && s.try(waitingID, waitingGz) || s.store(waitingID, waitingGz)) {
			finish(waiting, true)
			waiting, waitingGz, jobs = nil, nil, s.jobs
		}
		pause := time.Hour
		if len(s.files) > 0 || waiting != nil {
			pause = time.Until(s.next)
		}
		timer.Reset(max(pause, 0))
		select {
		case j, ok := <-jobs:
			if !ok {
				return
			}
			id, gz := newID(), s.compress(j.body)
			if len(s.files) == 0 && s.due() && s.try(id, gz) || s.store(id, gz) {
				finish(&j, true)
				continue
			}
			waiting, waitingID, waitingGz, jobs = &j, id, gz, nil
		case <-timer.C:
			if len(s.files) > 0 {
				s.sendOldest()
			}
		case <-s.stopping(waiting):
			// Disk dolu ve sunucu yok: konum ilerlemez, satırlar sonraki açılışta yeniden okunur
			finish(waiting, false)
			waiting, jobs = nil, s.jobs
		}
	}
}

func (s *sender) stopping(waiting *job) chan struct{} {
	if waiting == nil {
		return nil
	}
	return s.stop
}

func finish(j *job, ok bool) {
	if j.done != nil {
		j.done <- ok
	}
}

func newID() string {
	var b [8]byte
	rand.Read(b[:])
	return fmt.Sprintf("%019d-%s", time.Now().UnixNano(), hex.EncodeToString(b[:]))
}

func newZip() *gzip.Writer {
	z, _ := gzip.NewWriterLevel(io.Discard, gzip.BestSpeed)
	return z
}

func (s *sender) due() bool { return !time.Now().Before(s.next) }

func (s *sender) compress(b []byte) []byte {
	var out bytes.Buffer
	out.Grow(len(b)/4 + 512)
	s.zip.Reset(&out)
	s.zip.Write(b)
	s.zip.Close()
	return out.Bytes()
}

// try true dönerse paketin işi bitmiştir: yazıldı ya da sunucu onu hiç kabul etmeyecek.
func (s *sender) try(id string, gz []byte) bool {
	v := post(s.ctx, s.client, s.url, s.key, id, gz)
	if v.ok {
		if s.down {
			logf("%s: the server answers again, %d stored batches to send", s.name, len(s.files))
		}
		s.fails, s.next, s.down = 0, time.Time{}, false
		return true
	}
	if v.drop {
		logf("%s: a batch was refused and dropped: %v", s.name, v.err)
		return true
	}
	if !s.down {
		logf("%s: cannot send, keeping data until it works: %v", s.name, v.err)
		s.down = true
	}
	s.fails++
	s.next = time.Now().Add(max(backoff(s.fails), min(v.wait, s.patience)))
	return false
}

// backoff en çok 30 saniyedir: sunucu 90 saniye susan makineyi kapalı sayar, dönüşte hızlı davranılmalı.
func backoff(fails int) time.Duration {
	d := math.Min(30, math.Pow(2, float64(min(fails, 10)-1)))
	return time.Duration(d * (0.75 + mrand.Float64()/2) * float64(time.Second))
}

func (s *sender) store(id string, gz []byte) bool {
	size := int64(len(gz))
	if s.dir == "" || size > s.limit {
		return s.dropOld // metriğin beklemesine gerek yok
	}
	for s.used+size > s.limit {
		if !s.dropOld || len(s.files) == 0 {
			return false
		}
		if s.dropped++; s.dropped%100 == 1 {
			logf("%s: the disk buffer is full, dropping the oldest data", s.name)
		}
		s.remove()
	}
	if err := writeFile(filepath.Join(s.dir, id+".gz"), gz); err != nil {
		logf("%s: cannot write to the disk buffer: %v", s.name, err)
		if s.next.Before(time.Now().Add(time.Second)) {
			s.next = time.Now().Add(time.Second)
		}
		return s.dropOld
	}
	s.files = append(s.files, stored{id + ".gz", size})
	s.used += size
	return true
}

func (s *sender) remove() {
	f := s.files[0]
	os.Remove(filepath.Join(s.dir, f.name))
	s.files, s.used = s.files[1:], s.used-f.size
}

func (s *sender) sendOldest() {
	f := s.files[0]
	gz, err := os.ReadFile(filepath.Join(s.dir, f.name))
	if err != nil || len(gz) == 0 {
		s.remove()
		return
	}
	if s.try(strings.TrimSuffix(f.name, ".gz"), gz) {
		s.remove()
		if len(s.files) == 0 {
			logf("%s: all stored data is sent", s.name)
		}
	}
}

// batchLogs kayıtları paketler ve paket teslim edilince kaynakların konumunu ilerletir.
func batchLogs(in <-chan *record, s *sender, st *state) {
	const maxBytes, maxCount, maxWait = 512 << 10, 2000, 2 * time.Second
	var recs []*record
	size := 0
	timer := time.NewTimer(time.Hour)
	defer timer.Stop()
	send := func() {
		if len(recs) == 0 {
			return
		}
		done := make(chan bool, 1)
		s.jobs <- job{encodeLogs(recs), done}
		if <-done {
			for _, r := range recs {
				if r.Pos != nil {
					st.set(*r.Pos)
				}
			}
		}
		clear(recs)
		recs, size = recs[:0], 0
	}
	for {
		select {
		case r, ok := <-in:
			if !ok {
				send()
				return
			}
			if len(recs) == 0 {
				timer.Reset(maxWait)
			}
			n := r.size()
			if size > 0 && size+n > maxBytes {
				send()
				timer.Reset(maxWait)
			}
			recs, size = append(recs, r), size+n
			if len(recs) >= maxCount || size >= maxBytes {
				send()
			}
		case <-timer.C:
			send()
			timer.Reset(time.Hour)
		}
	}
}
