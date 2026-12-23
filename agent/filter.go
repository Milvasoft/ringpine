package main

import (
	"regexp"
	"sort"
	"strconv"
	"strings"
)

// Bu dosya hangi disk, dosya sistemi ve ağ arabiriminin sayılacağını belirler; işletim sisteminden bağımsız olduğu için
// her yerde sınanabilir.

var pseudoFS = map[string]bool{}

func init() {
	// Ağ dosya sistemleri de dışarıdadır: sunucusu kapalıyken statfs sonsuza dek bekleyebilir
	for _, x := range strings.Fields("autofs bdev binfmt_misc bpf cgroup cgroup2 configfs cpuset debugfs devfs devpts devtmpfs efivarfs fdescfs fusectl fuse.gvfsd-fuse fuse.lxcfs fuse.portal fuse.snapfuse hugetlbfs iso9660 mqueue none nsfs nullfs overlay pipefs proc procfs pstore ramfs rootfs rpc_pipefs securityfs selinuxfs sockfs squashfs sysfs tmpfs tracefs udf " +
		"9p afs ceph cifs drvfs fuse.ceph fuse.glusterfs fuse.grpcfuse fuse.rclone fuse.s3fs fuse.sshfs glusterfs lustre ncpfs nfs nfs4 smb3 smbfs virtiofs webdav") {
		pseudoFS[x] = true
	}
}

type mount struct {
	dev, root, point, fs, source string
	readOnly                     bool
}

// parseMounts /proc/1/mountinfo okur ve her aygıtın bir bağlamasını bırakır: kökten bağlanmış olanı, eşitse en kısa yolu.
func parseMounts(text string) []mount {
	best := map[string]mount{}
	for _, line := range strings.Split(text, "\n") {
		left, right, ok := strings.Cut(line, " - ")
		f, g := strings.Fields(left), strings.Fields(right)
		if !ok || len(f) < 6 || len(g) < 2 {
			continue
		}
		m := mount{dev: f[2], root: unescape(f[3]), point: unescape(f[4]), fs: g[0], source: unescape(g[1]), readOnly: len(g) > 2 && (g[2] == "ro" || strings.HasPrefix(g[2], "ro,"))}
		if pseudoFS[m.fs] || skipMount(m.point) {
			continue
		}
		key := m.dev
		if m.fs == "btrfs" || m.fs == "zfs" {
			key = m.source // her alt birimin aygıt numarası ayrıdır, alan ise ortaktır
			if m.fs == "zfs" {
				key, _, _ = strings.Cut(m.source, "/")
			}
		}
		old, has := best[key]
		whole := func(m mount) bool { return m.root == "/" }
		if !has || whole(m) && !whole(old) || whole(m) == whole(old) && len(m.point) < len(old.point) {
			best[key] = m
		}
	}
	out := make([]mount, 0, len(best))
	for _, m := range best {
		out = append(out, m)
	}
	sort.Slice(out, func(i, j int) bool { return out[i].point < out[j].point })
	return out
}

func skipMount(p string) bool {
	for _, x := range []string{"/proc", "/sys", "/dev", "/run", "/snap", "/var/snap", "/var/lib/docker", "/var/lib/containers", "/var/lib/containerd", "/var/lib/kubelet", "/var/lib/lxcfs", "/etc/hosts", "/etc/hostname", "/etc/resolv.conf"} {
		if p == x || strings.HasPrefix(p, x+"/") {
			// Verisi ayrı diskte duran kurulumda bu dizinin kendisi gerçek bir bağlamadır
			return p != "/var/lib/docker" && p != "/var/lib/containers" && p != "/var/lib/containerd"
		}
	}
	return false
}

var octal = regexp.MustCompile(`\\[0-7]{3}`)

func unescape(s string) string {
	if !strings.Contains(s, `\`) {
		return s
	}
	return octal.ReplaceAllStringFunc(s, func(x string) string {
		n, _ := strconv.ParseUint(x[1:], 8, 8)
		return string([]byte{byte(n)})
	})
}

var virtualDisk = regexp.MustCompile(`^(loop|ram|zram|dm-|md|sr|fd|nbd|drbd|zd)\d*`)
var diskPart = regexp.MustCompile(`^([shv]d[a-z]+\d+|xvd[a-z]+\d+|(nvme\d+n\d+|mmcblk\d+)p\d+|mmcblk\d+(boot|rpmb).*|nvme\d+c\d+n\d+)$`)

// parseDiskstats yalnızca bütün diskleri sayar: bölümler, LVM ve RAID aynı baytı ikinci kez gösterirdi.
func parseDiskstats(text string) (out []traffic) {
	for _, line := range strings.Split(text, "\n") {
		f := strings.Fields(line)
		if len(f) < 10 || virtualDisk.MatchString(f[2]) || diskPart.MatchString(f[2]) {
			continue
		}
		r, _ := strconv.ParseUint(f[5], 10, 64)
		w, _ := strconv.ParseUint(f[9], 10, 64)
		if r+w > 0 {
			out = append(out, traffic{f[2], r * 512, w * 512}) // çekirdek sektörü her diskte 512 bayttır
		}
	}
	return
}

// Köprü, sanal kablo, bağ (bond) ve VLAN aynı trafiği yeniden sayar. Tünel ve VPN (tun, wg) kalır.
var virtualNet = regexp.MustCompile(`(?i)^(lo\d*|veth.*|docker.*|br-.*|br\d+|virbr.*|vnet\d+|cni.*|flannel.*|cali.*|cilium.*|lxc.*|kube-.*|nodelocaldns|podman\d+|dummy\d+|ifb\d+|bond.*|team\d+|vlan.*|.*\.\d+|tunl\d+|sit\d+|gre.*|erspan\d+|ip6.*|ip_vti\d+|teql\d+|awdl\d+|llw\d+|anpi\d+|ap\d+|gif\d+|stf\d+|bridge\d+|utun\d+|loopback.*|vethernet.*|isatap.*|teredo.*|6to4.*|.*-0000|.*(wfp|qos|npcap|filter driver).*|local area connection\*.*)$`)

func parseNetDev(text string) (out []traffic) {
	for _, line := range strings.Split(text, "\n") {
		name, rest, ok := strings.Cut(line, ":")
		f := strings.Fields(rest)
		if name = strings.TrimSpace(name); !ok || len(f) < 9 || virtualNet.MatchString(name) {
			continue
		}
		in, _ := strconv.ParseUint(f[0], 10, 64)
		sent, _ := strconv.ParseUint(f[8], 10, 64)
		if in+sent > 0 {
			out = append(out, traffic{name, in, sent})
		}
	}
	return
}
