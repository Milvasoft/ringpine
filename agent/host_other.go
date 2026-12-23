//go:build !linux

package main

import (
	"context"
	"runtime"
	"sort"
	"strings"

	"github.com/shirou/gopsutil/v4/disk"
	"github.com/shirou/gopsutil/v4/net"
)

func volumes(ctx context.Context, _ *config) (out []volume) {
	parts, _ := disk.PartitionsWithContext(ctx, false)
	seen := map[string]bool{}
	for _, p := range parts {
		path := p.Mountpoint
		if pseudoFS[strings.ToLower(p.Fstype)] || seen[p.Device] {
			continue
		}
		if runtime.GOOS == "darwin" {
			// Bütün APFS birimleri aynı alanı paylaşır; kullanıcı verisi Data birimindedir
			if strings.HasPrefix(path, "/System/Volumes/") || strings.HasPrefix(path, "/private/") {
				continue
			}
			if path == "/" {
				path = "/System/Volumes/Data"
			}
		}
		u, err := disk.UsageWithContext(ctx, path)
		if err != nil && path != p.Mountpoint {
			u, err = disk.UsageWithContext(ctx, p.Mountpoint)
		}
		if err != nil || u.Total == 0 {
			continue
		}
		seen[p.Device] = true
		out = append(out, volume{p.Mountpoint, p.Device, u.Used, u.Free})
	}
	return
}

func disks(ctx context.Context) (out []traffic) {
	all, _ := disk.IOCountersWithContext(ctx)
	for name, d := range all {
		if d.ReadBytes+d.WriteBytes > 0 {
			out = append(out, traffic{name, d.ReadBytes, d.WriteBytes})
		}
	}
	sort.Slice(out, func(i, j int) bool { return out[i].Name < out[j].Name })
	return
}

func networks(ctx context.Context) (out []traffic) {
	all, _ := net.IOCountersWithContext(ctx, true)
	for _, n := range all {
		if !virtualNet.MatchString(n.Name) && n.BytesRecv+n.BytesSent > 0 {
			out = append(out, traffic{n.Name, n.BytesRecv, n.BytesSent})
		}
	}
	return
}

func arcSize() uint64 { return 0 }
