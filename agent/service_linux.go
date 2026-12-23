package main

import (
	"context"
	"errors"
	"fmt"
	"os"
	"os/exec"
	"os/user"
	"path/filepath"
	"strings"
)

const (
	binPath  = "/usr/local/bin/ringpine-agent"
	unitPath = "/etc/systemd/system/ringpine-agent.service"
)

func underServiceManager() bool { return false } // systemd için özel bir çalışma biçimi gerekmez
func runService() error         { return errors.New("not used on Linux") }

func unitText(groups []string) string {
	extra := ""
	if len(groups) > 0 {
		extra = "SupplementaryGroups=" + strings.Join(groups, " ") + "\n"
	}
	return `[Unit]
Description=Ringpine host agent
After=network-online.target
Wants=network-online.target

[Service]
ExecStart=` + binPath + ` run
EnvironmentFile=/etc/ringpine-agent/agent.env
Environment=RINGPINE_DATA_DIR=/var/lib/ringpine-agent
Restart=always
RestartSec=5
TimeoutStopSec=20
DynamicUser=yes
StateDirectory=ringpine-agent
StateDirectoryMode=0700
` + extra + `NoNewPrivileges=yes
ProtectSystem=strict
ProtectHome=read-only
ProtectControlGroups=yes
ProtectKernelTunables=yes
ProtectKernelModules=yes
RestrictSUIDSGID=yes
RestrictNamespaces=yes
LockPersonality=yes
CapabilityBoundingSet=
Nice=5
MemoryMax=128M

[Install]
WantedBy=multi-user.target
`
}

func systemctl(args ...string) error {
	out, err := exec.CommandContext(context.Background(), "systemctl", args...).CombinedOutput()
	if err != nil {
		return fmt.Errorf("systemctl %s: %w %s", strings.Join(args, " "), err, strings.TrimSpace(string(out)))
	}
	return nil
}

func install(args []string) error {
	if os.Geteuid() != 0 {
		return errors.New("install needs root, use sudo")
	}
	o, err := installSettings(args)
	if err != nil {
		return err
	}
	if _, err := os.Stat("/run/systemd/system"); err != nil {
		return errors.New("this machine does not use systemd; start \"ringpine-agent run\" with your own service manager")
	}
	// Var olmayan grup hizmetin başlamasını engeller, bu yüzden yalnızca bulunanlar yazılır
	var groups []string
	want := []string{"systemd-journal", "adm"}
	if o.docker {
		want = append(want, "docker")
	}
	for _, g := range want {
		if _, err := user.LookupGroup(g); err == nil {
			groups = append(groups, g)
		} else if g == "docker" {
			return errors.New("there is no \"docker\" group on this machine; set RINGPINE_DOCKER_HOST instead of using --docker")
		}
	}
	if err := copySelf(binPath); err != nil {
		return err
	}
	if err := os.MkdirAll(filepath.Dir(configPath()), 0o755); err != nil {
		return err
	}
	if err := writeFile(configPath(), envFileText(o.env)); err != nil {
		return err
	}
	if err := os.WriteFile(unitPath, []byte(unitText(groups)), 0o644); err != nil {
		return err
	}
	for _, a := range [][]string{{"daemon-reload"}, {"enable", serviceName}, {"restart", serviceName}} {
		if err := systemctl(a...); err != nil {
			return err
		}
	}
	fmt.Printf("Installed and started.\n  settings  %s\n  status    systemctl status %s\n  messages  journalctl -u %s\n", configPath(), serviceName, serviceName)
	return nil
}

func uninstall(purge bool) error {
	if os.Geteuid() != 0 {
		return errors.New("uninstall needs root, use sudo")
	}
	if _, err := os.Stat(unitPath); err == nil {
		if err := systemctl("disable", "--now", serviceName); err != nil {
			return err
		}
		if err := os.Remove(unitPath); err != nil {
			return err
		}
		if err := systemctl("daemon-reload"); err != nil {
			return err
		}
	}
	if err := os.Remove(binPath); err != nil && !os.IsNotExist(err) {
		return err
	}
	if purge {
		// DynamicUser verisi /var/lib/private altındadır, öteki yol ona bağdır
		for _, p := range []string{"/etc/ringpine-agent", "/var/lib/private/ringpine-agent", "/var/lib/ringpine-agent"} {
			if err := os.RemoveAll(p); err != nil {
				return err
			}
		}
	}
	fmt.Println("Removed.")
	return nil
}
