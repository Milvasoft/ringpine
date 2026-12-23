//go:build linux || darwin

package main

import (
	"os"

	"golang.org/x/sys/unix"
)

func hideInput() func() {
	fd := int(os.Stdin.Fd())
	old, err := unix.IoctlGetTermios(fd, termGet)
	if err != nil {
		return func() {} // uçbirim değil: boru veya dosya
	}
	quiet := *old
	quiet.Lflag &^= unix.ECHO
	unix.IoctlSetTermios(fd, termSet, &quiet)
	return func() { unix.IoctlSetTermios(fd, termSet, old) }
}
