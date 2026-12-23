package main

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/url"
	"os"
	"runtime"
	"strings"
	"sync"
	"time"
)

// Docker Engine API'sinin küçük bir parçası; Podman'ın uyumlu ucu da aynıdır.
// Yalnızca GET kullanılır, bu yüzden salt okunur bir soket vekiliyle çalışır.

type docker struct {
	base   string
	client *http.Client

	mu      sync.Mutex
	details map[string]*detail
	wake    chan struct{} // bir konteyner başladı veya durdu
}

type container struct {
	ID     string
	Names  []string
	Image  string
	State  string
	Status string
	Labels map[string]string
}

type detail struct {
	State struct {
		Status    string
		StartedAt time.Time
		Health    *struct{ Status string }
	}
	RestartCount int
	Config       struct {
		Tty      bool
		Hostname string
	}

	read time.Time
	seen string
}

func (c *container) name() string {
	for _, n := range c.Names {
		// Eski "link" adları /web/db biçimindedir
		if n = strings.TrimPrefix(n, "/"); !strings.Contains(n, "/") {
			return n
		}
	}
	return short(c.ID)
}

func (c *container) service() string {
	for _, l := range []string{"com.docker.compose.service", "com.docker.swarm.service.name", "io.kubernetes.container.name"} {
		if s := c.Labels[l]; s != "" {
			return s
		}
	}
	return c.name()
}

func short(id string) string {
	if len(id) > 12 {
		return id[:12]
	}
	return id
}

const agentLabel = "io.ringpine.agent"

// allowed ajanın kendi konteynerini hiçbir zaman seçmez: çıktısını göndermek yeni çıktı üretirdi.
func (c *container) allowed(f filter, what string) bool {
	if h, _ := os.Hostname(); c.Labels[agentLabel] == "true" || len(h) == 12 && strings.HasPrefix(c.ID, h) {
		return false
	}
	return !strings.EqualFold(c.Labels["ringpine."+what], "false") && f.allows(c.name(), c.Image, c.Labels)
}

func dockerAddress(c *config) string {
	if c.DockerHost != "" {
		return c.DockerHost
	}
	if runtime.GOOS == "windows" {
		return "npipe:////./pipe/docker_engine"
	}
	paths := []string{"/var/run/docker.sock", "/run/podman/podman.sock"}
	if d := os.Getenv("XDG_RUNTIME_DIR"); d != "" {
		paths = append(paths, d+"/docker.sock", d+"/podman/podman.sock")
	}
	for _, p := range paths {
		if i, err := os.Stat(p); err == nil && i.Mode()&os.ModeSocket != 0 {
			return "unix://" + p
		}
	}
	return ""
}

func newDocker(addr string) (*docker, error) {
	u, err := url.Parse(addr)
	if err != nil {
		return nil, errors.New("the Docker address is not valid")
	}
	d := &docker{base: "http://docker", details: map[string]*detail{}, wake: make(chan struct{}, 1)}
	t := &http.Transport{MaxIdleConnsPerHost: 4, IdleConnTimeout: time.Minute, DisableCompression: true, ReadBufferSize: 8 << 10, WriteBufferSize: 2 << 10}
	switch u.Scheme {
	case "unix":
		path := strings.TrimPrefix(addr, "unix://")
		t.DialContext = func(ctx context.Context, _, _ string) (net.Conn, error) {
			return (&net.Dialer{Timeout: 5 * time.Second}).DialContext(ctx, "unix", path)
		}
	case "npipe":
		path := strings.ReplaceAll(strings.TrimPrefix(addr, "npipe://"), "/", `\`)
		t.DialContext = func(ctx context.Context, _, _ string) (net.Conn, error) { return dialPipe(ctx, path) }
	case "tcp", "http", "https":
		if u.Scheme == "tcp" {
			u.Scheme = "http"
		}
		d.base = u.Scheme + "://" + u.Host + strings.TrimRight(u.Path, "/")
		t.DialContext = (&net.Dialer{Timeout: 5 * time.Second}).DialContext
	default:
		return nil, errors.New("the Docker address must start with unix://, npipe://, tcp:// or https://")
	}
	d.client = &http.Client{Transport: t}
	return d, nil
}

type apiError struct {
	Code int
	Text string
}

func (e *apiError) Error() string { return fmt.Sprintf("Docker answered %d %s", e.Code, e.Text) }

func (d *docker) open(ctx context.Context, path string) (io.ReadCloser, error) {
	req, err := http.NewRequestWithContext(ctx, "GET", d.base+path, nil)
	if err != nil {
		return nil, err
	}
	res, err := d.client.Do(req)
	if err != nil {
		return nil, err
	}
	if res.StatusCode != 200 {
		b, _ := io.ReadAll(io.LimitReader(res.Body, 300))
		res.Body.Close()
		return nil, &apiError{res.StatusCode, strings.TrimSpace(string(b))}
	}
	return res.Body, nil
}

func (d *docker) get(ctx context.Context, path string, to any) error {
	ctx, cancel := context.WithTimeout(ctx, 10*time.Second)
	defer cancel()
	body, err := d.open(ctx, path)
	if err != nil {
		return err
	}
	defer body.Close()
	err = json.NewDecoder(io.LimitReader(body, 32<<20)).Decode(to)
	io.Copy(io.Discard, io.LimitReader(body, 4<<10))
	return err
}

func (d *docker) containers(ctx context.Context) (out []container, err error) {
	return out, d.get(ctx, "/containers/json?all=1", &out)
}

// inspect sonucu saklanır; durum değişince, olay gelince veya bir dakika geçince yenilenir.
func (d *docker) inspect(ctx context.Context, c *container) (*detail, error) {
	health := c.State
	if i := strings.IndexByte(c.Status, '('); i >= 0 {
		health += c.Status[i:]
	}
	d.mu.Lock()
	x := d.details[c.ID]
	d.mu.Unlock()
	if x != nil && x.seen == health && time.Since(x.read) < time.Minute {
		return x, nil
	}
	x = &detail{read: time.Now(), seen: health}
	if err := d.get(ctx, "/containers/"+c.ID+"/json", x); err != nil {
		return nil, err
	}
	d.mu.Lock()
	d.details[c.ID] = x
	d.mu.Unlock()
	return x, nil
}

func (d *docker) forget(alive map[string]bool) {
	d.mu.Lock()
	for id := range d.details {
		if !alive[id] {
			delete(d.details, id)
		}
	}
	d.mu.Unlock()
}

// events kısa ömürlü konteynerlerin loglarını kaçırmamak içindir; vekil izin vermezse düzenli listeleme yeter.
func (d *docker) events(ctx context.Context, changed func(id string)) {
	warned := false
	for ctx.Err() == nil {
		body, err := d.open(ctx, "/events?filters="+url.QueryEscape(`{"type":["container"],"event":["start","die","health_status"]}`))
		if err != nil {
			var api *apiError
			if errors.As(err, &api) && !warned {
				logf("container events are not available, new containers are found every %s: %v", scanEvery, err)
				warned = true
			}
			sleep(ctx, time.Minute)
			continue
		}
		dec := json.NewDecoder(body)
		for {
			var e struct {
				ID    string `json:"id"`
				Actor struct{ ID string }
			}
			if dec.Decode(&e) != nil {
				break
			}
			if e.ID == "" {
				e.ID = e.Actor.ID
			}
			d.mu.Lock()
			delete(d.details, e.ID)
			d.mu.Unlock()
			changed(e.ID)
			select {
			case d.wake <- struct{}{}:
			default:
			}
		}
		body.Close()
		sleep(ctx, 2*time.Second)
	}
}

func sleep(ctx context.Context, d time.Duration) bool {
	t := time.NewTimer(d)
	defer t.Stop()
	select {
	case <-ctx.Done():
		return false
	case <-t.C:
		return true
	}
}
