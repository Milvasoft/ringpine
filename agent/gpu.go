package main

import (
	"bufio"
	"context"
	"os/exec"
	"strconv"
	"strings"
	"sync"
	"time"
)

type heat struct {
	Name string
	C    float64
}

type gpu struct {
	Name               string
	Load, Memory, Heat float64 // yüzde, MiB, derece; okunamayan -1
}

// gpuReader nvidia-smi'yi bir kez başlatır ve çıktısını izler: her ölçümde yeni süreç açmak işlemciyi boşa yorardı.
type gpuReader struct {
	mu  sync.Mutex
	all map[string]gpu
	at  time.Time
	ttl time.Duration
}

func startGPU(ctx context.Context, every time.Duration) *gpuReader {
	bin, err := exec.LookPath("nvidia-smi")
	if err != nil {
		return nil
	}
	g := &gpuReader{ttl: 3 * every}
	go func() {
		for wait := time.Second; ctx.Err() == nil; wait = min(wait*2, 10*time.Minute) {
			cmd := exec.CommandContext(ctx, bin, "--query-gpu=index,name,utilization.gpu,memory.used,temperature.gpu", "--format=csv,noheader,nounits", "-l", strconv.Itoa(int(every.Seconds())))
			cmd.WaitDelay = time.Second
			hideWindow(cmd)
			out, err := cmd.StdoutPipe()
			if err == nil && cmd.Start() == nil {
				for sc := bufio.NewScanner(out); sc.Scan(); {
					if i, x, ok := parseGPU(sc.Text()); ok {
						g.mu.Lock()
						if g.all == nil {
							g.all = map[string]gpu{}
						}
						g.all[i], g.at = x, time.Now()
						g.mu.Unlock()
					}
				}
				cmd.Wait()
			}
			sleep(ctx, wait)
		}
	}()
	return g
}

func parseGPU(line string) (string, gpu, bool) {
	f := strings.Split(line, ",")
	if len(f) != 5 {
		return "", gpu{}, false
	}
	num := func(s string) float64 {
		if v, err := strconv.ParseFloat(strings.TrimSpace(s), 64); err == nil {
			return v
		}
		return -1
	}
	return strings.TrimSpace(f[0]), gpu{strings.TrimSpace(f[1]), num(f[2]), num(f[3]), num(f[4])}, true
}

func (g *gpuReader) read() (out []gpu) {
	if g == nil {
		return nil
	}
	g.mu.Lock()
	defer g.mu.Unlock()
	if time.Since(g.at) > g.ttl {
		return nil
	}
	names := map[string]int{}
	for _, x := range g.all {
		names[x.Name]++
	}
	for i, x := range g.all {
		if names[x.Name] > 1 {
			x.Name += " #" + i
		}
		out = append(out, x)
	}
	return
}
