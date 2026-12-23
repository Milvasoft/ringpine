package main

import (
	"context"
	"os"
	"path/filepath"
	"strconv"
	"strings"

	"golang.org/x/sys/unix"
)

// procFile önce 1 numaralı sürecin görünümünü okur: konteyner içinde /proc/mounts ve /proc/net konteynerin kendisini gösterir.
func procFile(name string) string {
	proc := envDir("HOST_PROC", "/proc")
	for _, p := range []string{"1/" + name, "self/" + name} {
		if b, err := os.ReadFile(filepath.Join(proc, p)); err == nil && len(b) > 0 {
			return string(b)
		}
	}
	return ""
}

func volumes(_ context.Context, c *config) (out []volume) {
	for _, m := range parseMounts(procFile("mountinfo")) {
		path := filepath.Join(c.Root, m.point)
		var st unix.Stat_t
		// Bağlama bu konteynerden görünmüyorsa altındaki dizin başka aygıttadır: yanlış sayı yazma
		if unix.Stat(path, &st) != nil || m.fs != "btrfs" && m.fs != "zfs" && m.dev != strconv.Itoa(int(unix.Major(uint64(st.Dev))))+":"+strconv.Itoa(int(unix.Minor(uint64(st.Dev)))) {
			continue
		}
		// Salt okunur ve boş yeri olmayan aygıt bir imajdır: hep %100 dolu görünür, uyarı üretirdi
		if v, ok := statfs(path); ok && !(m.readOnly && v.Free == 0) {
			v.Mount, v.Device = m.point, m.source
			out = append(out, v)
		}
	}
	if len(out) == 0 {
		if v, ok := statfs(c.Root); ok {
			v.Mount, v.Device = "/", "root"
			out = append(out, v)
		}
	}
	return
}

func statfs(path string) (volume, bool) {
	var s unix.Statfs_t
	if unix.Statfs(path, &s) != nil || s.Blocks == 0 {
		return volume{}, false
	}
	size := uint64(s.Bsize)
	if s.Frsize > 0 {
		size = uint64(s.Frsize)
	}
	return volume{Used: (s.Blocks - s.Bfree) * size, Free: s.Bavail * size}, true
}

func disks(context.Context) []traffic {
	b, _ := os.ReadFile(filepath.Join(envDir("HOST_PROC", "/proc"), "diskstats"))
	return parseDiskstats(string(b))
}

func networks(context.Context) []traffic { return parseNetDev(procFile("net/dev")) }

func arcSize() uint64 {
	b, err := os.ReadFile(filepath.Join(envDir("HOST_PROC", "/proc"), "spl/kstat/zfs/arcstats"))
	if err != nil {
		return 0
	}
	var size, least uint64
	for _, line := range strings.Split(string(b), "\n") {
		if f := strings.Fields(line); len(f) == 3 {
			switch f[0] {
			case "size":
				size, _ = strconv.ParseUint(f[2], 10, 64)
			case "c_min":
				least, _ = strconv.ParseUint(f[2], 10, 64)
			}
		}
	}
	return size - min(size, least)
}
