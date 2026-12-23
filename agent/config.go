package main

import (
	"bufio"
	"errors"
	"fmt"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"runtime"
	"strconv"
	"strings"
	"time"
)

// version yayında -ldflags "-X main.version=..." ile yazılır.
var version = "0.1.0-dev"

type config struct {
	URL, Key, CAFile       string
	HostName, Env          string
	Attrs                  []kv
	Interval               time.Duration
	HostMetrics, GPU       bool
	ContainerMetrics       bool
	ContainerLogs, Journal bool
	DockerHost             string
	DockerSet              bool // adres elle verildiyse bulunamaması uyarı sebebidir
	Containers             filter
	Units                  filter
	Files                  []fileSource
	FilesExclude           []string
	DataDir                string
	BufferBytes            int64
	Root                   string // makinenin kök dizini, konteyner içinde /host/root
}

type fileSource struct{ Service, Glob string }

// settings ortam değişkenlerini, yoksa ayar dosyasını okur. Ortam değişkeni önceliklidir.
type settings struct{ file map[string]string }

func (s settings) get(name string) string {
	if v, ok := os.LookupEnv("RINGPINE_" + name); ok {
		return strings.TrimSpace(v)
	}
	return s.file["RINGPINE_"+name]
}

func (s settings) flag(name string, def bool) (bool, error) {
	switch v := strings.ToLower(s.get(name)); v {
	case "":
		return def, nil
	case "1", "true", "yes", "on":
		return true, nil
	case "0", "false", "no", "off":
		return false, nil
	default:
		return def, fmt.Errorf("RINGPINE_%s must be true or false, not %q", name, v)
	}
}

// envEscapes systemd'nin çift tırnak içinde tanıdığı kaçışlardır.
var envEscapes = regexp.MustCompile("\\\\([\"\\\\`$])")

func readEnvFile(path string) (map[string]string, error) {
	f, err := os.Open(path)
	if err != nil {
		return map[string]string{}, err
	}
	defer f.Close()
	out := map[string]string{}
	sc := bufio.NewScanner(f)
	for sc.Scan() {
		line := strings.TrimSpace(strings.TrimPrefix(sc.Text(), "\ufeff"))
		k, v, ok := strings.Cut(line, "=")
		if !ok || strings.HasPrefix(line, "#") {
			continue
		}
		v = strings.TrimSpace(v)
		if len(v) > 1 && (v[0] == '"' || v[0] == '\'') && v[len(v)-1] == v[0] {
			double := v[0] == '"'
			if v = v[1 : len(v)-1]; double {
				v = envEscapes.ReplaceAllString(v, "$1")
			}
		}
		out[strings.TrimSpace(k)] = v
	}
	return out, sc.Err()
}

func configPath() string {
	if p := os.Getenv("RINGPINE_CONFIG"); p != "" {
		return p
	}
	if runtime.GOOS == "windows" {
		return filepath.Join(programData(), "agent.env")
	}
	return "/etc/ringpine-agent/agent.env"
}

func programData() string {
	base := os.Getenv("ProgramData")
	if base == "" {
		base = `C:\ProgramData`
	}
	return filepath.Join(base, "ringpine-agent")
}

func defaultDataDir() string {
	switch runtime.GOOS {
	case "windows":
		return filepath.Join(programData(), "data")
	case "darwin":
		if d, err := os.UserConfigDir(); err == nil {
			return filepath.Join(d, "ringpine-agent")
		}
	}
	return "/var/lib/ringpine-agent"
}

func loadConfig() (*config, error) {
	file, err := readEnvFile(configPath())
	if err != nil && !os.IsNotExist(err) {
		// systemd dosyayı kendisi okuyup ortama koyar; ajan kullanıcısı onu okuyamayabilir
		if !os.IsPermission(err) || os.Getenv("RINGPINE_URL") == "" {
			return nil, fmt.Errorf("cannot read the settings file: %w", err)
		}
	}
	return parseConfig(settings{file})
}

func parseConfig(s settings) (*config, error) {
	c := &config{URL: strings.TrimRight(s.get("URL"), "/"), Key: s.get("KEY"), CAFile: s.get("CA_FILE"), HostName: s.get("HOST_NAME"), Env: s.get("ENVIRONMENT"),
		DockerHost: s.get("DOCKER_HOST"), DataDir: s.get("DATA_DIR"), Root: "/", Interval: 15 * time.Second, BufferBytes: 256 << 20}
	if c.URL != "" {
		if u, err := url.Parse(c.URL); err != nil || u.Host == "" || (u.Scheme != "http" && u.Scheme != "https") {
			return nil, errors.New("RINGPINE_URL must look like https://logs.example.com") // değer parola içerebilir, yazılmaz
		}
	}
	if p := s.get("KEY_FILE"); p != "" && c.Key == "" {
		b, err := os.ReadFile(p)
		if err != nil {
			return nil, fmt.Errorf("RINGPINE_KEY_FILE: %w", err)
		}
		c.Key = strings.TrimSpace(string(b))
	}
	if strings.ContainsAny(c.Key, "\r\n") {
		return nil, fmt.Errorf("the key must be a single line")
	}
	if v := s.get("INTERVAL"); v != "" {
		d, err := time.ParseDuration(v)
		if err != nil {
			if n, e := strconv.Atoi(v); e == nil {
				d, err = time.Duration(n)*time.Second, nil
			}
		}
		// Sunucu 90 saniye haber alamadığı makineyi kapalı sayar
		if err != nil || d < 5*time.Second || d > time.Minute {
			return nil, fmt.Errorf("RINGPINE_INTERVAL must be between 5s and 60s, not %q", v)
		}
		c.Interval = d
	}
	if v := s.get("BUFFER_MB"); v != "" {
		n, err := strconv.ParseInt(v, 10, 32)
		if err != nil || n < 8 {
			return nil, fmt.Errorf("RINGPINE_BUFFER_MB must be a number of at least 8, not %q", v)
		}
		c.BufferBytes = n << 20
	}
	var err error
	for _, f := range []struct {
		to   *bool
		name string
		def  bool
	}{{&c.HostMetrics, "HOST_METRICS", true}, {&c.GPU, "GPU", true}, {&c.ContainerMetrics, "CONTAINER_METRICS", true}, {&c.ContainerLogs, "CONTAINER_LOGS", false}, {&c.Journal, "JOURNAL", false}} {
		if *f.to, err = s.flag(f.name, f.def); err != nil {
			return nil, err
		}
	}
	if c.DockerHost == "" {
		c.DockerHost = os.Getenv("DOCKER_HOST")
	}
	c.DockerSet = c.DockerHost != ""
	c.Containers = newFilter(s.get("CONTAINERS_INCLUDE"), s.get("CONTAINERS_EXCLUDE"))
	c.Units = newFilter(s.get("JOURNAL_INCLUDE"), s.get("JOURNAL_EXCLUDE"))
	for _, x := range list(s.get("FILES")) {
		f := fileSource{Glob: x}
		if name, glob, ok := strings.Cut(x, "="); ok && !strings.ContainsAny(name, `/\*`) {
			f = fileSource{strings.TrimSpace(name), strings.TrimSpace(glob)}
		}
		if _, err := filepath.Match(f.Glob, ""); err != nil || !filepath.IsAbs(f.Glob) {
			return nil, fmt.Errorf("RINGPINE_FILES: %q is not an absolute path or pattern", f.Glob)
		}
		c.Files = append(c.Files, f)
	}
	c.FilesExclude = list(s.get("FILES_EXCLUDE"))
	for _, x := range list(s.get("ATTRIBUTES")) {
		k, v, ok := strings.Cut(x, "=")
		if !ok || k == "" {
			return nil, fmt.Errorf("RINGPINE_ATTRIBUTES must look like name=value,name=value")
		}
		c.Attrs = append(c.Attrs, str(strings.TrimSpace(k), strings.TrimSpace(v)))
	}
	if c.DataDir == "" {
		c.DataDir = defaultDataDir()
	}
	if c.Key == "" {
		b, err := os.ReadFile(filepath.Join(c.DataDir, keyFile))
		if err != nil && !os.IsNotExist(err) {
			return nil, fmt.Errorf("cannot read the saved key: %w", err)
		}
		c.Key = strings.TrimSpace(string(b))
	}
	if runtime.GOOS == "linux" {
		c.Root = mountedHost()
	}
	return c, nil
}

// address adrese yazılmış olabilecek kullanıcı adı ve parolayı göstermez.
func (c *config) address() string {
	u, err := url.Parse(c.URL)
	if err != nil {
		return "the server"
	}
	u.User, u.RawQuery = nil, ""
	return u.String()
}

// mountedHost makinenin dizinleri /host altına bağlandıysa onları kullanır (HOST_PROC gopsutil'in de okuduğu addır).
func mountedHost() string {
	for name, dir := range map[string]string{"HOST_PROC": "/host/proc", "HOST_SYS": "/host/sys"} {
		if os.Getenv(name) == "" {
			if _, err := os.Stat(dir); err == nil {
				os.Setenv(name, dir)
			}
		}
	}
	if r := os.Getenv("HOST_ROOT"); r != "" {
		return r
	}
	if _, err := os.Stat("/host/root/etc"); err == nil {
		return "/host/root"
	}
	return "/"
}

func envDir(name, def string) string {
	if v := os.Getenv(name); v != "" {
		return v
	}
	return def
}

func list(s string) (out []string) {
	for _, x := range strings.Split(s, ",") {
		if x = strings.TrimSpace(x); x != "" {
			out = append(out, x)
		}
	}
	return
}

// filter ada, imaja veya etikete göre seçer: "web-*", "image:nginx*", "label:team=shop", "label:debug".
type filter struct{ include, exclude []string }

func newFilter(in, ex string) filter { return filter{list(in), list(ex)} }

func (f filter) allows(name, image string, labels map[string]string) bool {
	any := func(rules []string) bool {
		for _, r := range rules {
			switch kind, rest, _ := strings.Cut(r, ":"); kind {
			case "label":
				k, want, valued := strings.Cut(rest, "=")
				if v, ok := labels[k]; ok && (!valued || wild(want, v)) {
					return true
				}
			case "image":
				if wild(rest, image) {
					return true
				}
			default:
				if wild(r, name) {
					return true
				}
			}
		}
		return false
	}
	return (len(f.include) == 0 || any(f.include)) && !any(f.exclude)
}

// wild yalnızca * ve ? bilir; path.Match'ten farkı * işaretinin / karakterini de kapsamasıdır (imaj adları).
func wild(p, s string) bool {
	star, mark, i, j := -1, 0, 0, 0
	for j < len(s) {
		switch {
		case i < len(p) && p[i] == '*':
			star, mark, i = i, j, i+1
		case i < len(p) && (p[i] == '?' || p[i] == s[j]):
			i, j = i+1, j+1
		case star >= 0:
			mark++
			i, j = star+1, mark
		default:
			return false
		}
	}
	return strings.Trim(p[i:], "*") == ""
}
