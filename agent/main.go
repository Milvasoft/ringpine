// ringpine-agent bir sunucunun ölçümlerini ve loglarını OTLP ile Ringpine'a gönderir.
package main

import (
	"context"
	"errors"
	"flag"
	"fmt"
	"net/url"
	"os"
	"os/signal"
	"path/filepath"
	"runtime"
	"runtime/debug"
	"sort"
	"strings"
	"sync"
	"syscall"
	"time"
)

const usage = `ringpine-agent sends the metrics and logs of this machine to a Ringpine server.

Usage: ringpine-agent [command]

  run         collect and send until stopped (default)
  once        collect once, print the result and send nothing
  check       test the address, the key and the access to Docker
  key         ask for the ingest key and keep it for "run"
  install     run as a systemd unit or a Windows service from now on
  uninstall   remove the service; the settings stay unless you add --purge
  version     print the version

Settings are environment variables, or lines in %s:
  RINGPINE_URL, RINGPINE_KEY (or RINGPINE_KEY_FILE), ... see the README for all of them.
`

func logf(format string, a ...any) {
	fmt.Fprintf(os.Stderr, "%s %s\n", time.Now().Format("2006-01-02 15:04:05"), fmt.Sprintf(format, a...))
}

func main() {
	// Az sayıda iş parçacığı ve sıkı çöp toplama: ajan ölçtüğü makineyi yormamalı
	if os.Getenv("GOMAXPROCS") == "" {
		runtime.GOMAXPROCS(min(2, runtime.NumCPU()))
	}
	if os.Getenv("GOGC") == "" {
		debug.SetGCPercent(50)
	}
	if os.Getenv("GOMEMLIMIT") == "" {
		debug.SetMemoryLimit(48 << 20)
	}
	cmd, args := "run", os.Args[1:]
	if len(args) > 0 {
		cmd, args = args[0], args[1:]
	}
	if err := dispatch(cmd, args); err != nil {
		fmt.Fprintln(os.Stderr, "ringpine-agent:", err)
		os.Exit(1)
	}
}

func dispatch(cmd string, args []string) error {
	switch cmd {
	case "version", "--version", "-v":
		fmt.Printf("ringpine-agent %s %s/%s %s\n", version, runtime.GOOS, runtime.GOARCH, runtime.Version())
		return nil
	case "help", "--help", "-h":
		fmt.Printf(usage, configPath())
		return nil
	case "install":
		return install(args)
	case "key":
		return saveKey()
	case "uninstall":
		fs := flag.NewFlagSet("uninstall", flag.ContinueOnError)
		purge := fs.Bool("purge", false, "also delete the settings, the positions and the disk buffer")
		if err := fs.Parse(args); err != nil {
			return err
		}
		return uninstall(*purge)
	case "run", "once", "check":
	default:
		return fmt.Errorf("unknown command %q, try: ringpine-agent help", cmd)
	}
	if len(args) > 0 {
		return fmt.Errorf("%s takes no arguments", cmd)
	}
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	if cmd == "run" && underServiceManager() {
		return runService()
	}
	c, err := loadConfig()
	if err != nil {
		return err
	}
	switch cmd {
	case "once":
		return once(ctx, c)
	case "check":
		return check(ctx, c)
	}
	return run(ctx, c)
}

func openDocker(c *config) (*docker, error) {
	if !c.ContainerMetrics && !c.ContainerLogs {
		return nil, nil
	}
	addr := dockerAddress(c)
	if addr == "" {
		if c.ContainerLogs {
			return nil, errors.New("container logs are on, but there is no Docker or Podman socket: mount it or set RINGPINE_DOCKER_HOST")
		}
		return nil, nil
	}
	return newDocker(addr)
}

func run(ctx context.Context, c *config) error {
	if c.URL == "" {
		return errors.New("RINGPINE_URL is not set, for example RINGPINE_URL=https://logs.example.com")
	}
	client, err := newClient(c.CAFile)
	if err != nil {
		return err
	}
	if err := os.MkdirAll(c.DataDir, 0o700); err != nil {
		logf("cannot use %s: positions and unsent data are kept in memory only: %v", c.DataDir, err)
		c.DataDir = ""
	}
	if u, _ := url.Parse(c.URL); u.Scheme == "http" && u.Hostname() != "localhost" && !strings.HasPrefix(u.Hostname(), "127.") && strings.Contains(u.Hostname(), ".") {
		logf("the address is http, so the key and the logs travel unencrypted; use https outside your own network")
	}
	if c.Key == "" {
		logf("no key is set; most servers refuse data without one, see: ringpine-agent key")
	}
	d, err := openDocker(c)
	if err != nil {
		return err
	}
	st := openState(c.DataDir)
	attrs := identity(ctx, c, d)
	logf("ringpine-agent %s started as %s, sending to %s", version, c.HostName, c.address())

	// Kapanışta gönderim biraz daha yaşar: önce kaynaklar durur, sonra eldekiler gider veya diske yazılır
	wire, cut := context.WithCancel(context.Background())
	defer cut()
	metrics := newSender(wire, c, client, "metrics", c.BufferBytes/4, true)
	logs := newSender(wire, c, client, "logs", c.BufferBytes*3/4, false)
	var senders, sources, batcher sync.WaitGroup
	senders.Add(2)
	go func() { defer senders.Done(); metrics.run() }()
	go func() { defer senders.Done(); logs.run() }()

	lines := make(chan *record, 256)
	batcher.Add(1)
	go func() { defer batcher.Done(); batchLogs(lines, logs, st) }()
	source := func(f func(context.Context)) {
		sources.Add(1)
		go func() { defer sources.Done(); f(ctx) }()
	}
	if c.ContainerLogs {
		l := &containerLogs{d: d, f: c.Containers, st: st, host: logHost(c), out: lines}
		go d.events(ctx, l.changed)
		source(l.run)
	}
	if c.Journal {
		source((&journalLogs{c: c, st: st, out: lines}).run)
	}
	if len(c.Files) > 0 {
		source((&fileLogs{c: c, st: st, out: lines}).run)
	}
	if c.HostMetrics || c.ContainerMetrics && d != nil {
		source(func(ctx context.Context) { collectLoop(ctx, c, d, attrs, metrics.jobs) })
	}
	source(func(ctx context.Context) {
		for sleep(ctx, 5*time.Second) {
			st.save()
		}
	})

	<-ctx.Done()
	logf("stopping")
	time.AfterFunc(5*time.Second, cut)
	close(metrics.stop)
	close(logs.stop)
	sources.Wait()
	close(lines)
	batcher.Wait()
	close(metrics.jobs)
	close(logs.jobs)
	senders.Wait()
	st.data.Alive = 0 // kapanış anı her durumda yazılsın
	st.save()
	return nil
}

func collectLoop(ctx context.Context, c *config, d *docker, attrs []kv, jobs chan<- job) {
	h := &hostMetrics{}
	if c.GPU && c.HostMetrics {
		h.gpu = startGPU(ctx, c.Interval)
	}
	h.prime()
	var cm *containerMetrics
	if c.ContainerMetrics && d != nil {
		cm = &containerMetrics{d: d, f: c.Containers, last: map[string]cpuSample{}}
	}
	// İlk ölçüm hemen değil bir saniye sonra: işlemci oranı için iki nokta gerekir
	wait := time.Second
	for sleep(ctx, wait) {
		began := time.Now()
		var all []resourceMetrics
		if c.HostMetrics {
			all = append(all, h.collect(ctx, c, attrs))
		}
		if cm != nil {
			all = append(all, cm.collect(ctx, attrs)...)
		}
		if body := encodeMetrics(all, began); len(body) > 0 {
			select {
			case jobs <- job{body: body}:
			default:
				logf("metrics: sending is too slow, one sample is skipped")
			}
		}
		wait = max(c.Interval-time.Since(began), time.Second)
	}
}

func once(ctx context.Context, c *config) error {
	d, err := openDocker(c)
	if err != nil {
		return err
	}
	attrs := identity(ctx, c, d)
	h := &hostMetrics{}
	if c.GPU && c.HostMetrics {
		h.gpu = startGPU(ctx, 5*time.Second)
	}
	h.prime()
	cm := &containerMetrics{d: d, f: c.Containers, last: map[string]cpuSample{}}
	containers := c.ContainerMetrics && d != nil
	if containers {
		cm.collect(ctx, attrs)
	}
	sleep(ctx, 2*time.Second)
	var all []resourceMetrics
	if c.HostMetrics {
		all = append(all, h.collect(ctx, c, attrs))
	}
	if containers {
		all = append(all, cm.collect(ctx, attrs)...)
	}
	for _, r := range all {
		printMetrics(r)
	}
	return nil
}

func printMetrics(r resourceMetrics) {
	show := func(all []kv) string {
		var s []string
		for _, a := range all {
			s = append(s, fmt.Sprintf("%s=%v", a.Key, a.Val))
		}
		return strings.Join(s, " ")
	}
	fmt.Println("#", show(r.Attrs))
	for _, m := range r.Metrics {
		for _, p := range m.Points {
			v := fmt.Sprintf("%.4g", p.Value)
			if p.Whole {
				v = fmt.Sprintf("%.0f", p.Value)
			}
			fmt.Printf("%-34s %16s %-10s %s\n", m.Name, v, m.Unit, show(p.Attrs))
		}
	}
	fmt.Println()
}

func check(ctx context.Context, c *config) error {
	if c.URL == "" {
		return errors.New("RINGPINE_URL is not set")
	}
	client, err := newClient(c.CAFile)
	if err != nil {
		return err
	}
	s := &sender{}
	s.zip = newZip()
	var bad []string
	for _, signal := range []string{"metrics", "logs"} {
		// Boş paket: adresi ve anahtarı sınar, hiçbir şey yazmaz
		if v := post(ctx, client, c.URL+"/v1/"+signal, c.Key, "", s.compress(nil)); v.err != nil {
			fmt.Printf("%-10s FAILED  %v\n", signal, v.err)
			bad = append(bad, signal)
		} else {
			fmt.Printf("%-10s ok      %s/v1/%s\n", signal, c.address(), signal)
		}
	}
	if d, err := openDocker(c); err != nil {
		fmt.Printf("%-10s FAILED  %v\n", "containers", err)
		bad = append(bad, "containers")
	} else if d != nil {
		all, err := d.containers(ctx)
		switch {
		case err == nil:
			fmt.Printf("%-10s ok      %d found\n", "containers", len(all))
		case c.DockerSet || c.ContainerLogs:
			fmt.Printf("%-10s FAILED  %v\n", "containers", err)
			bad = append(bad, "containers")
		default:
			fmt.Printf("%-10s none    %v\n", "containers", err)
		}
	}
	for _, f := range c.Files {
		paths, _ := filepath.Glob(f.Glob)
		sort.Strings(paths)
		fmt.Printf("%-10s %d files match %s\n", "files", len(paths), f.Glob)
	}
	if len(bad) > 0 {
		return fmt.Errorf("not working: %s", strings.Join(bad, ", "))
	}
	return nil
}
