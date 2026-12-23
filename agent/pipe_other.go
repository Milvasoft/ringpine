//go:build !windows

package main

import (
	"context"
	"errors"
	"net"
	"os/exec"
)

func dialPipe(context.Context, string) (net.Conn, error) {
	return nil, errors.New("npipe:// addresses work on Windows only")
}

func hideWindow(*exec.Cmd) {}
