package main

import (
	"context"
	"crypto/sha256"
	"encoding/hex"
	"os"
	"path/filepath"
	"runtime"
	"strings"
	"time"

	"github.com/shirou/gopsutil/v4/cpu"
	gohost "github.com/shirou/gopsutil/v4/host"
	"github.com/shirou/gopsutil/v4/load"
	"github.com/shirou/gopsutil/v4/mem"
)

type volume struct {
	Mount, Device string
	Used, Free    uint64
}

type traffic struct {
	Name    string
	In, Out uint64 // diskte okunan/yazılan, ağda alınan/gönderilen
}

type hostMetrics struct {
	gpu  *gpuReader
	last cpu.TimesStat
}

// identity makinenin özellikleridir; konteyner içinde makinenin bağlanan dosyalarından okunur.
func identity(ctx context.Context, c *config, d *docker) []kv {
	name := c.HostName
	inside := c.Root != "/" || os.Getenv("HOST_PROC") != ""
	if name == "" && inside {
		b, _ := os.ReadFile(filepath.Join(c.Root, "etc/hostname"))
		if name = strings.TrimSpace(string(b)); (name == "" || c.Root == "/") && d != nil {
			var info struct{ Name string }
			if d.get(ctx, "/info", &info) == nil {
				name = info.Name
			}
		}
	}
	if name == "" {
		name, _ = os.Hostname()
		if inside {
			logf("the name of the machine is not readable, using %q; set RINGPINE_HOST_NAME", name)
		}
	}
	c.HostName = name
	out := []kv{str("service.name", "host"), str("host.name", name)}
	if id := machineID(ctx, c, inside); id != "" {
		// Ham makine kimliği gizli tutulmalıdır (machine-id(5)); özeti de aynı işi görür
		sum := sha256.Sum256([]byte("ringpine-agent:" + id))
		out = append(out, str("host.id", hex.EncodeToString(sum[:16])))
	}
	out = append(out, str("host.arch", runtime.GOARCH), str("os.type", runtime.GOOS))
	if s := osDescription(ctx, c); s != "" {
		out = append(out, str("os.description", s))
	}
	out = append(out, str("ringpine.agent.version", version))
	return append(out, extra(c)...)
}

func extra(c *config) (out []kv) {
	if c.Env != "" {
		out = append(out, str("deployment.environment.name", c.Env))
	}
	return append(out, c.Attrs...)
}

// logHost log satırlarına yazılan kısa makine bilgisidir; işletim sistemi bilgisi her satırda yinelenmez.
func logHost(c *config) []kv { return append([]kv{str("host.name", c.HostName)}, extra(c)...) }

func machineID(ctx context.Context, c *config, inside bool) string {
	if runtime.GOOS == "linux" {
		for _, p := range []string{"etc/machine-id", "var/lib/dbus/machine-id"} {
			if b, err := os.ReadFile(filepath.Join(c.Root, p)); err == nil && len(b) > 8 {
				return strings.TrimSpace(string(b))
			}
		}
		if inside {
			return ""
		}
	}
	id, _ := gohost.HostIDWithContext(ctx)
	return id
}

func osDescription(ctx context.Context, c *config) string {
	if runtime.GOOS == "linux" {
		for _, p := range []string{"etc/os-release", "usr/lib/os-release"} {
			if m, err := readEnvFile(filepath.Join(c.Root, p)); err == nil && m["PRETTY_NAME"] != "" {
				return m["PRETTY_NAME"]
			}
		}
		return ""
	}
	name, _, v, err := gohost.PlatformInformationWithContext(ctx)
	if err != nil {
		return ""
	}
	if name == "darwin" {
		name = "macOS"
	}
	return strings.TrimSpace(name + " " + v)
}

// busy iki ölçüm arasında işlemcinin çalıştığı orandır. Disk beklemesi (iowait) boş sayılır.
func busy(a, b cpu.TimesStat) (float64, bool) {
	// Guest süresi User içinde zaten vardır, ayrıca toplanmaz
	total := func(t cpu.TimesStat) float64 {
		return t.User + t.System + t.Idle + t.Nice + t.Iowait + t.Irq + t.Softirq + t.Steal
	}
	all, idle := total(b)-total(a), b.Idle+b.Iowait-a.Idle-a.Iowait
	if total(a) == 0 || all <= 0 {
		return 0, false
	}
	return min(1, max(0, 1-idle/all)), true
}

func (h *hostMetrics) prime() {
	if t, err := cpu.Times(false); err == nil && len(t) > 0 {
		h.last = t[0]
	}
}

func (h *hostMetrics) collect(ctx context.Context, c *config, attrs []kv) resourceMetrics {
	r := resourceMetrics{Attrs: attrs}
	add := func(name, unit string, counter bool, p ...point) {
		if len(p) > 0 {
			r.Metrics = append(r.Metrics, metric{name, unit, counter, p})
		}
	}
	one := func(v float64, attrs ...kv) point { return point{attrs, v, false} }
	whole := func(v uint64, attrs ...kv) point { return point{attrs, float64(v), true} }

	if up, err := gohost.UptimeWithContext(ctx); err == nil {
		r.Start = time.Now().Add(-time.Duration(up) * time.Second)
		add("system.uptime", "s", false, whole(up))
	}
	if t, err := cpu.TimesWithContext(ctx, false); err == nil && len(t) > 0 {
		if v, ok := busy(h.last, t[0]); ok {
			add("system.cpu.utilization", "1", false, one(v))
		}
		h.last = t[0]
	}
	if n, err := cpu.CountsWithContext(ctx, true); err == nil && n > 0 {
		add("system.cpu.logical.count", "{cpu}", false, whole(uint64(n)))
	}
	if runtime.GOOS != "windows" { // Windows'ta yük ortalaması yoktur
		if l, err := load.AvgWithContext(ctx); err == nil {
			add("system.cpu.load_average.1m", "{thread}", false, one(l.Load1))
			add("system.cpu.load_average.5m", "{thread}", false, one(l.Load5))
			add("system.cpu.load_average.15m", "{thread}", false, one(l.Load15))
		}
	}
	if m, err := mem.VirtualMemoryWithContext(ctx); err == nil && m.Total > 0 {
		used, free, cached := memoryParts(m.Total, m.Available, m.Free, arcSize())
		add("system.memory.usage", "By", false, whole(used, str("state", "used")), whole(free, str("state", "free")), whole(cached, str("state", "cached")))
		add("system.memory.limit", "By", false, whole(m.Total))
		add("system.memory.utilization", "1", false, one(float64(used)/float64(m.Total)))
	}
	if s, err := mem.SwapMemoryWithContext(ctx); err == nil && s.Total > 0 {
		add("system.paging.usage", "By", false, whole(s.Used, str("state", "used")), whole(s.Total-min(s.Used, s.Total), str("state", "free")))
	}
	var usage, share []point
	for _, v := range volumes(ctx, c) {
		usage = append(usage, whole(v.Used, str("mountpoint", v.Mount), str("device", v.Device), str("state", "used")), whole(v.Free, str("mountpoint", v.Mount), str("device", v.Device), str("state", "free")))
		if all := v.Used + v.Free; all > 0 {
			share = append(share, one(float64(v.Used)/float64(all), str("mountpoint", v.Mount)))
		}
	}
	add("system.filesystem.usage", "By", false, usage...)
	add("system.filesystem.utilization", "1", false, share...)
	flow := func(name, in, out string, all []traffic) {
		var p []point
		for _, t := range all {
			p = append(p, whole(t.In, str("device", t.Name), str("direction", in)), whole(t.Out, str("device", t.Name), str("direction", out)))
		}
		add(name, "By", true, p...)
	}
	flow("system.disk.io", "read", "write", disks(ctx))
	flow("system.network.io", "receive", "transmit", networks(ctx))
	var heat []point
	for _, t := range temperatures(ctx) {
		heat = append(heat, one(t.C, str("name", t.Name)))
	}
	var load, memory []point
	for _, g := range h.gpu.read() {
		n := str("name", g.Name)
		if g.Load >= 0 {
			load = append(load, one(g.Load/100, n))
		}
		if g.Memory >= 0 {
			memory = append(memory, whole(uint64(g.Memory)<<20, n))
		}
		if g.Heat > 0 {
			heat = append(heat, one(g.Heat, n))
		}
	}
	add("hw.temperature", "Cel", false, heat...)
	add("hw.gpu.utilization", "1", false, load...)
	add("hw.gpu.memory.usage", "By", false, memory...)
	return r
}

// memoryParts önbelleği kullanılandan ayırır. ZFS önbelleği çekirdeğin hesabında kullanılan görünür, ama geri verilebilir.
func memoryParts(total, available, free, arc uint64) (used, unused, cached uint64) {
	used = total - min(available, total)
	if arc < used {
		used -= arc
	}
	free = min(free, total-used)
	return used, free, total - used - free
}
