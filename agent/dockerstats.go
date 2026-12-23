package main

import (
	"context"
	"errors"
	"os"
	"sync"
	"time"
)

type stats struct {
	Read     time.Time `json:"read"`
	NumProcs uint32    `json:"num_procs"` // yalnızca Windows konteynerlerinde
	CPU      struct {
		Usage struct {
			Total uint64 `json:"total_usage"`
		} `json:"cpu_usage"`
		System uint64 `json:"system_cpu_usage"`
	} `json:"cpu_stats"`
	Memory struct {
		Usage   uint64            `json:"usage"`
		Limit   uint64            `json:"limit"`
		Private uint64            `json:"privateworkingset"`
		Stats   map[string]uint64 `json:"stats"`
	} `json:"memory_stats"`
	Networks map[string]struct {
		Rx uint64 `json:"rx_bytes"`
		Tx uint64 `json:"tx_bytes"`
	} `json:"networks"`
}

func (s *stats) windows() bool { return s.NumProcs > 0 && s.CPU.System == 0 }

// memory sayfa önbelleğinin geri verilebilir kısmını düşer ("docker stats" ile aynı hesap).
func (s *stats) memory() uint64 {
	if s.windows() {
		return s.Memory.Private
	}
	for _, k := range []string{"total_inactive_file", "inactive_file"} {
		if v, ok := s.Memory.Stats[k]; ok && v < s.Memory.Usage {
			return s.Memory.Usage - v
		}
	}
	return s.Memory.Usage
}

type cpuSample struct {
	at    time.Time
	total uint64
}

// cores iki ölçüm arasında kullanılan çekirdek sayısıdır. Yeniden başlayan konteynerde sayaç sıfırlanır: o ölçüm atlanır.
func cores(a, b cpuSample, tick time.Duration) (float64, bool) {
	wall := b.at.Sub(a.at)
	if a.at.IsZero() || wall <= 0 || b.total < a.total {
		return 0, false
	}
	return float64(b.total-a.total) * float64(tick) / float64(wall), true
}

type containerMetrics struct {
	d    *docker
	f    filter
	last map[string]cpuSample
	fail bool
}

func (m *containerMetrics) collect(ctx context.Context, host []kv) []resourceMetrics {
	all, err := m.d.containers(ctx)
	if err != nil {
		// Docker kurulu değilse söylenecek bir şey yoktur
		if !m.fail && ctx.Err() == nil && !errors.Is(err, os.ErrNotExist) {
			logf("cannot read the containers: %v", err)
			m.fail = true
		}
		return nil
	}
	m.fail = false
	out := make([]*resourceMetrics, len(all))
	alive := map[string]bool{}
	var mu sync.Mutex
	var wg sync.WaitGroup
	slots := make(chan struct{}, 4)
	for i := range all {
		c := &all[i]
		alive[c.ID] = true
		if !c.allowed(m.f, "metrics") {
			continue
		}
		wg.Add(1)
		slots <- struct{}{}
		go func() {
			defer func() { <-slots; wg.Done() }()
			out[i] = m.one(ctx, c, host, &mu)
		}()
	}
	wg.Wait()
	for id := range m.last {
		if !alive[id] {
			delete(m.last, id)
		}
	}
	m.d.forget(alive)
	var res []resourceMetrics
	for _, r := range out {
		if r != nil {
			res = append(res, *r)
		}
	}
	return res
}

func (m *containerMetrics) one(ctx context.Context, c *container, host []kv, mu *sync.Mutex) *resourceMetrics {
	r := &resourceMetrics{Attrs: containerAttrs(c, host)}
	gauge := func(name, unit string, v float64, whole bool, attrs ...kv) {
		r.Metrics = append(r.Metrics, metric{Name: name, Unit: unit, Points: []point{{attrs, v, whole}}})
	}
	running := 0.0
	if c.State == "running" {
		running = 1
	}
	health := "none"
	if x, err := m.d.inspect(ctx, c); err == nil {
		if x.State.Health != nil && x.State.Health.Status != "" {
			health = x.State.Health.Status
		}
		if x.Config.Hostname != "" {
			// Uygulamalar loga bu adı yazar; sunucu satırı makineyle bununla eşler
			r.Attrs = append(r.Attrs, str("container.hostname", x.Config.Hostname))
		}
		gauge("container.restarts", "{restart}", float64(x.RestartCount), true)
		if running == 1 && !x.State.StartedAt.IsZero() {
			r.Start = x.State.StartedAt
			gauge("container.uptime", "s", max(0, time.Since(x.State.StartedAt).Seconds()), false)
		}
	}
	gauge("container.state", "", running, true, str("state", c.State), str("health", health))
	if running == 0 {
		return r
	}
	var s stats
	// one-shot olmadan Docker ikinci ölçüm için bir saniye bekler
	if err := m.d.get(ctx, "/containers/"+c.ID+"/stats?stream=false&one-shot=true", &s); err != nil {
		return r
	}
	now, tick := cpuSample{s.Read, s.CPU.Usage.Total}, time.Nanosecond
	if s.windows() {
		tick = 100 * time.Nanosecond
	}
	mu.Lock()
	before := m.last[c.ID]
	m.last[c.ID] = now
	mu.Unlock()
	if v, ok := cores(before, now, tick); ok {
		gauge("container.cpu.utilization", "1", v, false)
	}
	if s.Memory.Usage > 0 || s.windows() {
		gauge("container.memory.usage", "By", float64(s.memory()), true)
	}
	if s.Memory.Limit > 0 {
		gauge("container.memory.limit", "By", float64(s.Memory.Limit), true)
	}
	if len(s.Networks) > 0 {
		var rx, tx uint64
		for _, n := range s.Networks {
			rx, tx = rx+n.Rx, tx+n.Tx
		}
		r.Metrics = append(r.Metrics, metric{Name: "container.network.io", Unit: "By", Counter: true, Points: []point{{[]kv{str("direction", "receive")}, float64(rx), true}, {[]kv{str("direction", "transmit")}, float64(tx), true}}})
	}
	return r
}

func containerAttrs(c *container, host []kv) []kv {
	out := []kv{str("service.name", c.service()), str("container.name", c.name()), str("container.id", short(c.ID)), str("container.image.name", c.Image)}
	for _, a := range host {
		if a.Key != "service.name" {
			out = append(out, a)
		}
	}
	return out
}
