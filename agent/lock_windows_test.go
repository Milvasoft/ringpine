package main

import (
	"os"
	"os/exec"
	"path/filepath"
	"strings"
	"testing"

	"golang.org/x/sys/windows"
)

// testLock yönetici hakkı istemeden sınar: sınamayı çalıştıran kullanıcı da tam yetkili ve sahiptir.
func testLock(t *testing.T) *lock {
	me, err := windows.GetCurrentProcessToken().GetTokenUser()
	if err != nil {
		t.Fatal(err)
	}
	admins, _ := windows.CreateWellKnownSid(windows.WinBuiltinAdministratorsSid)
	guests, _ := windows.CreateWellKnownSid(windows.WinBuiltinGuestsSid) // hizmet hesabının yerine
	// Yönetici olarak açılan süreçte yeni dosyaların sahibi Administrators grubudur
	return &lock{full: []string{"SY", "BA", me.User.Sid.String()}, owner: me.User.Sid, trusted: []*windows.SID{me.User.Sid, admins}, reader: guests}
}

func rights(t *testing.T, path string) string {
	sd, err := windows.GetNamedSecurityInfo(path, windows.SE_FILE_OBJECT, windows.OWNER_SECURITY_INFORMATION|windows.DACL_SECURITY_INFORMATION)
	if err != nil {
		t.Fatal(err)
	}
	return sd.String()
}

func TestLocksTheFolder(t *testing.T) {
	l, everyone := testLock(t), "WD"
	base := t.TempDir()
	// Kalıntı: herkese açık ama güvenilen birine ait klasör düzeltilir
	old := filepath.Join(base, "old")
	os.MkdirAll(filepath.Join(old, "data"), 0o700)
	os.WriteFile(filepath.Join(old, "agent.env"), []byte("x"), 0o600)
	os.WriteFile(filepath.Join(old, "data", "state.json"), []byte("x"), 0o600)
	if out, err := exec.Command("icacls", old, "/grant", "*S-1-1-0:(OI)(CI)F").CombinedOutput(); err != nil {
		t.Fatal(string(out))
	}
	if !strings.Contains(rights(t, filepath.Join(old, "agent.env")), ";;;"+everyone+")") {
		t.Fatal("the test did not open the folder to everyone")
	}
	for _, root := range []string{old, filepath.Join(base, "new")} {
		if err := l.apply(root); err != nil {
			t.Fatal(err)
		}
		for _, p := range []string{root, filepath.Join(root, "agent.env"), filepath.Join(root, "data", "state.json")} {
			if _, err := os.Stat(p); err != nil {
				continue
			}
			s := rights(t, p)
			if !strings.Contains(s, "O:"+l.owner.String()) && !strings.Contains(s, "O:LA") || !strings.Contains(s, "D:P") || strings.Count(s, "(") != 4 || strings.Contains(s, everyone+")") {
				t.Errorf("%s: %s", p, s)
			}
			if canWrite := strings.Contains(s, "0x1301bf"); canWrite != strings.Contains(p, "data") {
				t.Errorf("%s: %s", p, s)
			}
		}
	}
	if _, err := os.ReadFile(filepath.Join(old, "agent.env")); err != nil {
		t.Error(err)
	}
}

func TestRefusesAPreparedFolder(t *testing.T) {
	l, base := testLock(t), t.TempDir()
	must := func(path, why string) {
		t.Helper()
		if err := l.apply(path); err == nil || !strings.Contains(err.Error(), why) {
			t.Errorf("%s: %v", path, err)
		}
	}
	target := filepath.Join(base, "target")
	os.MkdirAll(target, 0o700)
	before := rights(t, target)
	junction := func(at string) {
		if out, err := exec.Command("cmd", "/c", "mklink", "/J", at, target).CombinedOutput(); err != nil {
			t.Fatal(string(out))
		}
	}
	link := filepath.Join(base, "link")
	junction(link)
	must(link, "is a link")
	inside := filepath.Join(base, "inside")
	os.MkdirAll(inside, 0o700)
	junction(filepath.Join(inside, "data"))
	must(inside, "is a link")
	if rights(t, target) != before {
		t.Error("the rights of the target of a link were changed")
	}
	hard := filepath.Join(base, "hard")
	os.MkdirAll(hard, 0o700)
	os.WriteFile(filepath.Join(target, "f"), nil, 0o600)
	if err := os.Link(filepath.Join(target, "f"), filepath.Join(hard, "agent.env")); err != nil {
		t.Fatal(err)
	}
	must(hard, "is the same file")
	foreign := filepath.Join(base, "foreign")
	os.MkdirAll(foreign, 0o700)
	system, _ := windows.CreateWellKnownSid(windows.WinLocalSystemSid)
	l.trusted = []*windows.SID{system}
	must(foreign, "does not belong")
}
