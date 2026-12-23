package main

import (
	"context"
	"net"
	"os"
	"os/exec"
	"syscall"
	"time"

	"golang.org/x/sys/windows"
)

type pipeConn struct{ *os.File }
type pipeAddr string

func (p pipeAddr) Network() string     { return "npipe" }
func (p pipeAddr) String() string      { return string(p) }
func (c pipeConn) LocalAddr() net.Addr { return pipeAddr(c.Name()) }
func (c pipeConn) RemoteAddr() net.Addr {
	return pipeAddr(c.Name())
}

// dialPipe Docker Desktop'ın adlandırılmış borusunu açar. FILE_FLAG_OVERLAPPED olmadan aynı anda okuma ve yazma kilitlenir.
func dialPipe(ctx context.Context, path string) (net.Conn, error) {
	p, err := windows.UTF16PtrFromString(path)
	if err != nil {
		return nil, err
	}
	for {
		h, err := windows.CreateFile(p, windows.GENERIC_READ|windows.GENERIC_WRITE, 0, nil, windows.OPEN_EXISTING, windows.FILE_FLAG_OVERLAPPED|windows.SECURITY_SQOS_PRESENT|windows.SECURITY_ANONYMOUS, 0)
		if err == nil {
			return pipeConn{os.NewFile(uintptr(h), path)}, nil
		}
		if err != windows.ERROR_PIPE_BUSY || !sleep(ctx, 20*time.Millisecond) {
			return nil, &net.OpError{Op: "dial", Net: "npipe", Addr: pipeAddr(path), Err: err}
		}
	}
}

func hideWindow(cmd *exec.Cmd) { cmd.SysProcAttr = &syscall.SysProcAttr{HideWindow: true} }
