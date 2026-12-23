//go:build !linux && !windows

package main

import "errors"

func underServiceManager() bool { return false }
func runService() error         { return errors.New("not used here") }

func install([]string) error {
	return errors.New("install works on Linux with systemd and on Windows; on macOS start \"ringpine-agent run\" with launchd, see the README")
}

func uninstall(bool) error { return errors.New("there is nothing to remove on this system") }
