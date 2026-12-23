package main

import (
	"math"
	"testing"
	"time"

	"github.com/shirou/gopsutil/v4/cpu"
)

func TestCounters(t *testing.T) {
	a := cpu.TimesStat{User: 10, System: 5, Idle: 80, Iowait: 5}
	b := cpu.TimesStat{User: 14, System: 6, Idle: 94, Iowait: 6}
	if v, ok := busy(a, b); !ok || math.Abs(v-0.25) > 1e-9 {
		t.Errorf("%v %v", v, ok)
	}
	if _, ok := busy(cpu.TimesStat{}, b); ok {
		t.Error("a share without a first sample")
	}
	if _, ok := busy(b, b); ok {
		t.Error("a share of no time")
	}
	now := time.Now()
	if v, ok := cores(cpuSample{now, 1e9}, cpuSample{now.Add(2 * time.Second), 4e9}, time.Nanosecond); !ok || v != 1.5 {
		t.Errorf("%v %v", v, ok)
	}
	if _, ok := cores(cpuSample{now, 4e9}, cpuSample{now.Add(time.Second), 1e9}, time.Nanosecond); ok {
		t.Error("a counter that went back gave a value")
	}
	used, free, cached := memoryParts(100, 60, 20, 10)
	if used != 30 || free != 20 || cached != 50 {
		t.Error(used, free, cached)
	}
	if used, free, cached = memoryParts(100, 200, 200, 0); used+free+cached != 100 {
		t.Error(used, free, cached)
	}
}

func TestMounts(t *testing.T) {
	got := parseMounts(`22 1 0:21 / /proc rw - proc proc rw
30 1 8:2 / / rw - ext4 /dev/sda2 rw
31 30 8:2 /var/lib/docker/volumes/x /var/lib/docker/volumes/x rw - ext4 /dev/sda2 rw
32 30 8:2 /srv /mnt/bind rw - ext4 /dev/sda2 rw
33 30 8:1 / /boot/efi rw - vfat /dev/sda1 rw
34 30 8:17 / /mnt/my\040disk rw master:1 - xfs /dev/sdb1 rw
35 30 0:40 / /var/lib/docker/overlay2/a/merged rw - overlay overlay rw
36 30 7:1 / /snap/core/1 ro - squashfs /dev/loop1 ro
37 30 0:50 / /mnt/share rw - nfs4 nas:/x rw
38 30 0:60 /@ /data rw - btrfs /dev/sdc rw
39 30 0:61 /@home /data/home rw - btrfs /dev/sdc rw
40 30 0:25 / /run rw - tmpfs tmpfs rw`)
	want := []string{"/", "/boot/efi", "/data", "/mnt/my disk"}
	if len(got) != len(want) {
		t.Fatalf("%+v", got)
	}
	for i := range want {
		if got[i].point != want[i] {
			t.Errorf("%+v", got[i])
		}
	}
}

func TestDevices(t *testing.T) {
	d := parseDiskstats(`   8       0 sda 100 0 2000 0 50 0 4000 0 0 0 0
   8       1 sda1 90 0 1900 0 50 0 4000 0 0 0 0
 259       0 nvme0n1 1 0 10 0 1 0 20 0 0 0 0
 259       1 nvme0n1p1 1 0 10 0 1 0 20 0 0 0 0
 253       0 dm-0 1 0 10 0 1 0 20 0 0 0 0
   7       0 loop0 1 0 10 0 1 0 20 0 0 0 0
   9       0 md0 1 0 10 0 1 0 20 0 0 0 0`)
	if len(d) != 2 || d[0] != (traffic{"sda", 1024000, 2048000}) || d[1].Name != "nvme0n1" {
		t.Errorf("%+v", d)
	}
	n := parseNetDev(`Inter-|   Receive  |  Transmit
 face |bytes packets errs drop fifo frame compressed multicast|bytes packets
    lo: 10 1 0 0 0 0 0 0 10 1 0 0 0 0 0 0
  eth0: 1000 1 0 0 0 0 0 0 2000 1 0 0 0 0 0 0
veth1a:5 1 0 0 0 0 0 0 5 1 0 0 0 0 0 0
docker0: 5 1 0 0 0 0 0 0 5 1 0 0 0 0 0 0
br-0f1: 5 1 0 0 0 0 0 0 5 1 0 0 0 0 0 0
eth0.100: 5 1 0 0 0 0 0 0 5 1 0 0 0 0 0 0
   wg0: 7 1 0 0 0 0 0 0 8 1 0 0 0 0 0 0`)
	if len(n) != 2 || n[0] != (traffic{"eth0", 1000, 2000}) || n[1].Name != "wg0" {
		t.Errorf("%+v", n)
	}
	for _, x := range []string{"Ethernet", "Wi-Fi", "enp3s0", "en0", "wlan0", "Ethernet 2"} {
		if virtualNet.MatchString(x) {
			t.Errorf("%s was left out", x)
		}
	}
	for _, x := range []string{"Ethernet-WFP Native MAC Layer LightWeight Filter-0000", "vEthernet (WSL)", "Loopback Pseudo-Interface 1", "bond0", "awdl0"} {
		if !virtualNet.MatchString(x) {
			t.Errorf("%s was counted", x)
		}
	}
	if i, g, ok := parseGPU("0, NVIDIA GeForce RTX 4090, 37, 1024, [N/A]"); !ok || i != "0" || g.Load != 37 || g.Memory != 1024 || g.Heat != -1 {
		t.Errorf("%+v", g)
	}
}

func TestMetricEncoding(t *testing.T) {
	start := time.Unix(1000, 0)
	b := encodeMetrics([]resourceMetrics{{Attrs: []kv{str("host.name", "a")}, Start: start, Metrics: []metric{
		{"system.disk.io", "By", true, []point{{[]kv{str("device", "sda")}, 5, true}}},
		{"system.cpu.utilization", "1", false, []point{{nil, 0.5, false}}},
	}}}, time.Unix(2000, 0))
	rm := decode(t, b).sub(t, 1)[0]
	if attrs(t, rm.sub(t, 1)[0].sub(t, 1))["host.name"] != "a" {
		t.Error("resource")
	}
	ms := rm.sub(t, 2)[0].sub(t, 2)
	sum, gauge := ms[0].sub(t, 7)[0], ms[1].sub(t, 5)[0]
	p := sum.sub(t, 1)[0]
	if ms[0].text(1) != "system.disk.io" || ms[0].text(3) != "By" || sum[2][0] != uint64(2) || sum[3][0] != uint64(1) || p[6][0] != uint64(5) || p[2][0] != uint64(1000e9) || p[3][0] != uint64(2000e9) || attrs(t, p.sub(t, 7))["device"] != "sda" {
		t.Errorf("%v", ms[0])
	}
	if math.Float64frombits(gauge.sub(t, 1)[0][4][0].(uint64)) != 0.5 {
		t.Error("gauge")
	}
}
