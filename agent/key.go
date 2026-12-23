package main

import (
	"bufio"
	"errors"
	"fmt"
	"io"
	"os"
	"os/signal"
	"path/filepath"
	"strings"
)

// Anahtar komut satırına yazılırsa kabuk geçmişinde, süreç listesinde ve "docker inspect" çıktısında kalır.
// Bu yüzden sorulur ya da standart girdiden okunur ve yalnızca sahibinin okuyabildiği dosyada saklanır.

const keyFile = "key"

func askKey() (string, error) {
	fmt.Fprint(os.Stderr, "Ingest key (not shown while you type): ")
	restore := hideInput()
	defer func() { restore(); fmt.Fprintln(os.Stderr) }()
	// Ctrl+C uçbirimi yazıları göstermez halde bırakmasın
	stop := make(chan os.Signal, 1)
	signal.Notify(stop, os.Interrupt)
	defer signal.Stop(stop)
	go func() {
		if _, ok := <-stop; ok {
			restore()
			os.Exit(130)
		}
	}()
	return readKey(os.Stdin)
}

func readKey(in io.Reader) (string, error) {
	line, err := bufio.NewReader(io.LimitReader(in, 4096)).ReadString('\n')
	if err != nil && (err != io.EOF || line == "") {
		return "", errors.New("no key was given")
	}
	// Bazı uçbirimler yapıştırılan metni işaretler arasına alır
	line = strings.NewReplacer("\x1b[200~", "", "\x1b[201~", "").Replace(line)
	if line = strings.TrimSpace(line); strings.ContainsFunc(line, func(r rune) bool { return r <= ' ' || r > '~' }) {
		return "", errors.New("the key holds characters that a key never has, copy it again")
	}
	return line, nil
}

func saveKey() error {
	file, err := readEnvFile(configPath())
	if err != nil && !os.IsNotExist(err) {
		return err
	}
	dir := settings{file}.get("DATA_DIR")
	if dir == "" {
		dir = defaultDataDir()
	}
	k, err := askKey()
	if err != nil {
		return err
	}
	if k == "" {
		return errors.New("no key was given")
	}
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return err
	}
	if err := writeFile(filepath.Join(dir, keyFile), []byte(k)); err != nil {
		return err
	}
	fmt.Println("Saved. Start the agent again if it is running.")
	return nil
}
