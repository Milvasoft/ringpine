package main

import (
	"os"
	"path/filepath"
	"strings"
	"testing"
)

func TestSettings(t *testing.T) {
	dir := t.TempDir()
	key := filepath.Join(dir, "key")
	os.WriteFile(key, []byte("secret\n"), 0o600)
	log := filepath.Join(dir, "*.log")
	c, err := parseConfig(settings{map[string]string{"RINGPINE_URL": "https://logs.example.com/", "RINGPINE_KEY_FILE": key, "RINGPINE_INTERVAL": "30", "RINGPINE_FILES": "web=" + log + ", " + log, "RINGPINE_ATTRIBUTES": "team=shop"}})
	if err != nil {
		t.Fatal(err)
	}
	if c.URL != "https://logs.example.com" || c.Key != "secret" || c.Interval.Seconds() != 30 || len(c.Files) != 2 || c.Files[0].Service != "web" || c.Files[1].Glob != log || c.ContainerLogs || !c.HostMetrics {
		t.Errorf("%+v", c)
	}
	for k, v := range map[string]string{"URL": "logs.example.com", "INTERVAL": "2m", "JOURNAL": "maybe", "FILES": "relative/*.log", "BUFFER_MB": "1", "KEY": "a\nb"} {
		if _, err := parseConfig(settings{map[string]string{"RINGPINE_" + k: v}}); err == nil {
			t.Errorf("%s=%q was accepted", k, v)
		}
	}
	// Kurulumun yazdığı dosya aynen geri okunur
	env := map[string]string{"RINGPINE_FILES": `C:\logs\a b\*.log`, "RINGPINE_KEY": "a#b", "RINGPINE_URL": "https://x", "RINGPINE_A": `it's C:\new "x" $HOME ` + "`id`", "RINGPINE_B": `\'`, "RINGPINE_C": "'", "RINGPINE_D": `"q"`, "RINGPINE_E": `a\\b`}
	p := filepath.Join(dir, "agent.env")
	os.WriteFile(p, envFileText(env), 0o600)
	got, err := readEnvFile(p)
	if err != nil || len(got) != len(env) {
		t.Fatal(got, err)
	}
	for k, v := range env {
		if got[k] != v {
			t.Errorf("%s: %q", k, got[k])
		}
	}
}

func TestQuotesForSystemd(t *testing.T) {
	// Beklenenler systemd'nin EnvironmentFile kurallarındandır
	for v, want := range map[string]string{`it's C:\x`: `X="it's C:\\x"`, `C:\x`: `X='C:\x'`, "plain-1": "X=plain-1", "$a": "X='$a'", "'$a`": "X=\"'\\$a\\`\""} {
		if got := strings.Split(string(envFileText(map[string]string{"X": v})), "\n")[1]; got != want {
			t.Errorf("%s: %s", v, got)
		}
	}
}

func TestSecretsStayHidden(t *testing.T) {
	c, err := parseConfig(settings{map[string]string{"RINGPINE_URL": "https://user:pass@logs.example.com/base?token=x", "RINGPINE_DATA_DIR": t.TempDir()}})
	if err != nil {
		t.Fatal(err)
	}
	if got := c.address(); got != "https://logs.example.com/base" {
		t.Error(got)
	}
	for _, x := range []string{"user:pass@logs.example.com", "ftp://user:pass@x"} {
		if _, err := parseConfig(settings{map[string]string{"RINGPINE_URL": x}}); err == nil || strings.Contains(err.Error(), "pass") {
			t.Error(err)
		}
		if _, err := newDocker(x); err == nil || strings.Contains(err.Error(), "pass") {
			t.Error(err)
		}
	}
	client, _ := newClient("")
	if v := post(t.Context(), client, "http://user:pass@127.0.0.1:1/", "", "", nil); v.err == nil || strings.Contains(v.err.Error(), "user") {
		t.Error(v.err)
	}
}

func TestSavedKey(t *testing.T) {
	dir := t.TempDir()
	os.WriteFile(filepath.Join(dir, keyFile), []byte("saved\n"), 0o600)
	env := map[string]string{"RINGPINE_DATA_DIR": dir}
	if c, err := parseConfig(settings{env}); err != nil || c.Key != "saved" {
		t.Error(c, err)
	}
	env["RINGPINE_KEY"] = "given"
	if c, _ := parseConfig(settings{env}); c.Key != "given" {
		t.Error(c.Key)
	}
	for in, want := range map[string]string{"abc\r\nnext": "abc", " abc ": "abc", "\x1b[200~abc\x1b[201~\n": "abc", "\n": ""} {
		if got, err := readKey(strings.NewReader(in)); err != nil || got != want {
			t.Errorf("%q: %q %v", in, got, err)
		}
	}
	for _, in := range []string{"", "a b\n", "ключ\n"} {
		if _, err := readKey(strings.NewReader(in)); err == nil {
			t.Errorf("%q was accepted", in)
		}
	}
}

func TestFilter(t *testing.T) {
	labels := map[string]string{"team": "shop", "debug": ""}
	for _, c := range []struct {
		in, ex string
		want   bool
	}{{"", "", true}, {"web-*", "", true}, {"api", "", false}, {"", "web-?", true}, {"", "web-1?", false}, {"label:team=shop", "", true}, {"label:team=x", "", false}, {"", "label:debug", false}, {"image:ghcr.io/*", "", true}, {"web-*", "image:*:1.2", false}} {
		if got := newFilter(c.in, c.ex).allows("web-12", "ghcr.io/shop/web:1.2", labels); got != c.want {
			t.Errorf("%+v", c)
		}
	}
	own := container{ID: strings.Repeat("a", 64), Labels: map[string]string{agentLabel: "true"}}
	off := container{ID: strings.Repeat("b", 64), Labels: map[string]string{"ringpine.logs": "false"}}
	if own.allowed(filter{}, "logs") || off.allowed(filter{}, "logs") || !off.allowed(filter{}, "metrics") {
		t.Error("labels")
	}
}
