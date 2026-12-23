package main

import (
	"context"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"time"

	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/svc"
	"golang.org/x/sys/windows/svc/mgr"
)

func underServiceManager() bool {
	ok, err := svc.IsWindowsService()
	return err == nil && ok
}

type service struct{}

func (service) Execute(_ []string, requests <-chan svc.ChangeRequest, status chan<- svc.Status) (bool, uint32) {
	status <- svc.Status{State: svc.StartPending}
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	done := make(chan error, 1)
	go func() {
		c, err := loadConfig()
		if err == nil {
			err = run(ctx, c)
		}
		done <- err
	}()
	status <- svc.Status{State: svc.Running, Accepts: svc.AcceptStop | svc.AcceptShutdown}
	for {
		select {
		case err := <-done:
			if err != nil {
				logf("%v", err)
				return true, 1
			}
			return false, 0
		case r := <-requests:
			switch r.Cmd {
			case svc.Interrogate:
				status <- r.CurrentStatus
			case svc.Stop, svc.Shutdown:
				status <- svc.Status{State: svc.StopPending, WaitHint: 15000}
				cancel()
			}
		}
	}
}

// runService hizmetin ekranı olmadığı için iletileri veri dizinindeki dosyaya yazar; dosya açılışta 1 MB'ı aşmışsa baştan başlar.
func runService() error {
	dir := defaultDataDir()
	os.MkdirAll(dir, 0o700)
	path, mode := filepath.Join(dir, "agent.log"), os.O_CREATE|os.O_WRONLY|os.O_APPEND
	if i, err := os.Stat(path); err == nil && i.Size() > 1<<20 {
		mode |= os.O_TRUNC
	}
	if f, err := os.OpenFile(path, mode, 0o600); err == nil {
		os.Stderr = f
	}
	return svc.Run(serviceName, service{})
}

func programDir() string {
	base := os.Getenv("ProgramFiles")
	if base == "" {
		base = `C:\Program Files`
	}
	return filepath.Join(base, "ringpine-agent")
}

func install(args []string) error {
	if !windows.GetCurrentProcessToken().IsElevated() {
		return errors.New("install needs an administrator: open the terminal with \"Run as administrator\"")
	}
	// Eski ayarlar ancak klasörün kime ait olduğu anlaşıldıktan sonra okunur
	guard, err := adminLock()
	if err != nil {
		return err
	}
	if err := guard.apply(programData()); err != nil {
		return err
	}
	o, err := installSettings(args)
	if err != nil {
		return err
	}
	m, err := mgr.Connect()
	if err != nil {
		return err
	}
	defer m.Disconnect()
	if s, err := m.OpenService(serviceName); err == nil {
		err := stopService(s)
		s.Close()
		if err != nil {
			return err
		}
	}
	exe := filepath.Join(programDir(), "ringpine-agent.exe")
	if err := copySelf(exe); err != nil {
		return err
	}
	if err := os.MkdirAll(defaultDataDir(), 0o700); err != nil {
		return err
	}
	// Hizmet kendi sanal hesabıyla, yönetici hakkı olmadan çalışır; Docker borusu ise yönetici ister
	account := `NT SERVICE\` + serviceName
	if o.docker {
		account = "LocalSystem"
	}
	conf := mgr.Config{DisplayName: "Ringpine host agent", Description: "Sends the metrics and logs of this machine to a Ringpine server.", StartType: mgr.StartAutomatic, DelayedAutoStart: true, ServiceStartName: account}
	s, err := m.OpenService(serviceName)
	if err != nil {
		if s, err = m.CreateService(serviceName, exe, conf, "run"); err != nil {
			return err
		}
	} else {
		old, err := s.Config()
		if err != nil {
			s.Close()
			return err
		}
		old.ServiceStartName, old.StartType = account, mgr.StartAutomatic
		if err := s.UpdateConfig(old); err != nil {
			s.Close()
			return err
		}
	}
	defer s.Close()
	s.SetRecoveryActions([]mgr.RecoveryAction{{Type: mgr.ServiceRestart, Delay: 5 * time.Second}, {Type: mgr.ServiceRestart, Delay: 30 * time.Second}, {Type: mgr.ServiceRestart, Delay: time.Minute}}, 86400)
	if err := writeFile(configPath(), envFileText(o.env)); err != nil {
		return err
	}
	if !o.docker {
		if guard.reader, _, _, err = windows.LookupSID("", account); err != nil {
			return fmt.Errorf("the account of the service is not known: %w", err)
		}
	}
	if err := guard.apply(programData()); err != nil {
		return err
	}
	if err := s.Start(); err != nil {
		return err
	}
	fmt.Printf("Installed and started.\n  settings  %s\n  status    sc query %s\n  messages  %s\n", configPath(), serviceName, filepath.Join(defaultDataDir(), "agent.log"))
	return nil
}

func stopService(s *mgr.Service) error {
	st, err := s.Query()
	if err != nil || st.State == svc.Stopped {
		return err
	}
	if _, err := s.Control(svc.Stop); err != nil {
		return err
	}
	for range 100 {
		if st, err = s.Query(); err != nil || st.State == svc.Stopped {
			return err
		}
		time.Sleep(200 * time.Millisecond)
	}
	return errors.New("the service did not stop in 20 seconds")
}

func uninstall(purge bool) error {
	if !windows.GetCurrentProcessToken().IsElevated() {
		return errors.New("uninstall needs an administrator: open the terminal with \"Run as administrator\"")
	}
	m, err := mgr.Connect()
	if err != nil {
		return err
	}
	defer m.Disconnect()
	if s, err := m.OpenService(serviceName); err == nil {
		err = stopService(s)
		if err == nil {
			err = s.Delete()
		}
		s.Close()
		if err != nil {
			return err
		}
	}
	exe := filepath.Join(programDir(), "ringpine-agent.exe")
	if err := os.Remove(exe); err != nil && !os.IsNotExist(err) {
		fmt.Printf("Delete this file yourself, it is still in use: %s\n", exe)
	} else {
		os.Remove(programDir())
	}
	if purge {
		if err := os.RemoveAll(programData()); err != nil {
			return err
		}
	}
	fmt.Println("Removed.")
	return nil
}
