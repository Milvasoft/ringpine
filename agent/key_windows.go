package main

import (
	"os"

	"golang.org/x/sys/windows"
)

func hideInput() func() {
	h := windows.Handle(os.Stdin.Fd())
	var old uint32
	if windows.GetConsoleMode(h, &old) != nil {
		return func() {} // uçbirim değil: boru veya dosya
	}
	windows.SetConsoleMode(h, old&^windows.ENABLE_ECHO_INPUT)
	return func() { windows.SetConsoleMode(h, old) }
}
