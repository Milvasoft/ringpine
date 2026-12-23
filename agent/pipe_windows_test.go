package main

import (
	"net/http"
	"testing"

	"golang.org/x/sys/windows"
)

// Boru üzerinden HTTP: aynı anda okuma ve yazmanın kilitlenmediğini gösterir. Gerçek Docker'a dokunmaz.
func TestNamedPipe(t *testing.T) {
	name := `\\.\pipe\ringpine-agent-test`
	p, _ := windows.UTF16PtrFromString(name)
	h, err := windows.CreateNamedPipe(p, windows.PIPE_ACCESS_DUPLEX, windows.PIPE_TYPE_BYTE|windows.PIPE_WAIT, 1, 4096, 4096, 0, nil)
	if err != nil {
		t.Fatal(err)
	}
	defer windows.CloseHandle(h)
	go func() {
		windows.ConnectNamedPipe(h, nil)
		buf := make([]byte, 4096)
		for range 2 {
			var n uint32
			if windows.ReadFile(h, buf, &n, nil) != nil {
				return
			}
			windows.WriteFile(h, []byte("HTTP/1.1 200 OK\r\nContent-Length: 2\r\n\r\n[]"), &n, nil)
		}
	}()
	d, err := newDocker("npipe:////./pipe/ringpine-agent-test")
	if err != nil {
		t.Fatal(err)
	}
	for range 2 {
		if all, err := d.containers(t.Context()); err != nil || len(all) != 0 {
			t.Fatal(all, err)
		}
	}
	d.client.Transport.(*http.Transport).CloseIdleConnections()
}
