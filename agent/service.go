package main

import (
	"errors"
	"flag"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"sort"
	"strings"
)

const serviceName = "ringpine-agent"

type installOptions struct {
	docker bool
	env    map[string]string
}

// installSettings verilen ayarları ve ortamdaki RINGPINE_* değişkenlerini var olan dosyanın üzerine ekler.
func installSettings(args []string) (*installOptions, error) {
	fs := flag.NewFlagSet("install", flag.ContinueOnError)
	addr := fs.String("url", "", "address of the server, the same as RINGPINE_URL")
	keyFile := fs.String("key-file", "", "file that holds the ingest key; its content is copied into the settings")
	docker := fs.Bool("docker", false, "let the service read the Docker socket (this is as powerful as administrator rights)")
	if err := fs.Parse(args); err != nil {
		return nil, err
	}
	if fs.NArg() > 0 {
		return nil, fmt.Errorf("unexpected argument %q", fs.Arg(0))
	}
	env, err := readEnvFile(configPath())
	if err != nil && !os.IsNotExist(err) {
		return nil, err
	}
	for _, x := range os.Environ() {
		if k, v, _ := strings.Cut(x, "="); strings.HasPrefix(k, "RINGPINE_") && k != "RINGPINE_CONFIG" && k != "RINGPINE_KEY_FILE" && v != "" {
			env[k] = v
		}
	}
	if *addr != "" {
		env["RINGPINE_URL"] = *addr
	}
	if *keyFile == "" {
		*keyFile = os.Getenv("RINGPINE_KEY_FILE")
	}
	if *keyFile != "" {
		b, err := os.ReadFile(*keyFile)
		if err != nil {
			return nil, err
		}
		env["RINGPINE_KEY"] = strings.TrimSpace(string(b))
	}
	if env["RINGPINE_URL"] == "" {
		return nil, errors.New("give the address of the server: ringpine-agent install --url https://logs.example.com")
	}
	if env["RINGPINE_KEY"] == "" {
		k, err := askKey()
		if err != nil {
			return nil, fmt.Errorf("%w; for an install without questions use --key-file", err)
		}
		if k != "" {
			env["RINGPINE_KEY"] = k
		}
	}
	for k, v := range env {
		if strings.ContainsAny(v, "\r\n") {
			return nil, fmt.Errorf("%s must be a single line", k)
		}
	}
	if !*docker && strings.EqualFold(env["RINGPINE_CONTAINER_LOGS"], "true") && env["RINGPINE_DOCKER_HOST"] == "" {
		return nil, errors.New("container logs need access to Docker: add --docker, or set RINGPINE_DOCKER_HOST to a read-only socket proxy")
	}
	// Hatalı ayarla kurulan hizmet sessizce yeniden başlayıp dururdu
	if _, err := parseConfigFrom(env); err != nil {
		return nil, err
	}
	return &installOptions{*docker, env}, nil
}

func parseConfigFrom(env map[string]string) (*config, error) { return parseConfig(settings{env}) }

var envSpecial = strings.NewReplacer(`\`, `\\`, `"`, `\"`, "`", "\\`", "$", `\$`)

func envFileText(env map[string]string) []byte {
	var keys []string
	for k := range env {
		keys = append(keys, k)
	}
	sort.Strings(keys)
	b := strings.Builder{}
	b.WriteString("# Settings of ringpine-agent. Restart the service after a change.\n")
	for _, k := range keys {
		v := env[k]
		// systemd tek tırnağın içini olduğu gibi bırakır, çift tırnakta dört işaretin önünde ters bölü ister
		if strings.Contains(v, "'") {
			v = `"` + envSpecial.Replace(v) + `"`
		} else if strings.ContainsAny(v, " \t#;\\\"$`") {
			v = "'" + v + "'"
		}
		fmt.Fprintf(&b, "%s=%s\n", k, v)
	}
	return []byte(b.String())
}

func copySelf(to string) error {
	self, err := os.Executable()
	if err != nil {
		return err
	}
	if self, err = filepath.EvalSymlinks(self); err != nil {
		return err
	}
	if a, e1 := os.Stat(self); e1 == nil {
		if b, e2 := os.Stat(to); e2 == nil && os.SameFile(a, b) {
			return nil
		}
	}
	in, err := os.Open(self)
	if err != nil {
		return err
	}
	defer in.Close()
	if err := os.MkdirAll(filepath.Dir(to), 0o755); err != nil {
		return err
	}
	// Çalışan dosyanın üzerine yazılamaz, ama yerine yenisi konabilir
	tmp := to + ".new"
	out, err := os.OpenFile(tmp, os.O_CREATE|os.O_WRONLY|os.O_TRUNC, 0o755)
	if err != nil {
		return err
	}
	_, err = io.Copy(out, in)
	if e := out.Close(); err == nil {
		err = e
	}
	if err == nil {
		err = os.Rename(tmp, to)
	}
	return err
}
