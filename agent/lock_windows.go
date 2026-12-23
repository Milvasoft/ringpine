package main

import (
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"unsafe"

	"golang.org/x/sys/windows"
)

// ProgramData'da herkes klasör açabilir. Sıradan bir kullanıcı ajanın klasörünü önceden açmışsa sahibi odur:
// anahtarı okuyabilir, ayarları değiştirip hizmete kendi istediğini yaptırabilirdi. Bu yüzden klasör
// yalnızca güvenilen birininse kullanılır ve hakları baştan yazılır.

type lock struct {
	full    []string       // tam yetkililer: sistem ve yöneticiler
	owner   *windows.SID   // yeni sahip
	trusted []*windows.SID // var olan dosyaların kabul edilen sahipleri
	reader  *windows.SID   // hizmetin hesabı: ayarları okur, veri klasörüne yazar; yoksa nil
}

func adminLock() (*lock, error) {
	admins, err := windows.CreateWellKnownSid(windows.WinBuiltinAdministratorsSid)
	if err != nil {
		return nil, err
	}
	system, err := windows.CreateWellKnownSid(windows.WinLocalSystemSid)
	if err != nil {
		return nil, err
	}
	me, err := windows.GetCurrentProcessToken().GetTokenUser()
	if err != nil {
		return nil, err
	}
	l := &lock{full: []string{"SY", "BA"}, owner: admins, trusted: []*windows.SID{admins, system, me.User.Sid}}
	// Veri klasöründeki dosyaları hizmetin sanal hesabı yazmıştır
	if sid, _, _, err := windows.LookupSID("", `NT SERVICE\`+serviceName); err == nil {
		l.trusted = append(l.trusted, sid)
	}
	return l, nil
}

func (l *lock) acl(dir, writable bool) (*windows.ACL, error) {
	flags := ""
	if dir {
		flags = "OICI"
	}
	s := "D:P"
	for _, who := range l.full {
		s += fmt.Sprintf("(A;%s;FA;;;%s)", flags, who)
	}
	if l.reader != nil {
		rights := "0x1200a9" // okuma ve gezinme
		if writable {
			rights = "0x1301bf" // değiştirme
		}
		s += fmt.Sprintf("(A;%s;%s;;;%s)", flags, rights, l.reader)
	}
	sd, err := windows.SecurityDescriptorFromString(s)
	if err != nil {
		return nil, err
	}
	acl, _, err := sd.DACL()
	return acl, err
}

// apply klasörü (yoksa açar) ve içindekileri denetleyip kilitler. Önce klasörün kendisi kilitlenir,
// böylece içeriği denetlenirken değişemez.
func (l *lock) apply(root string) error {
	if _, err := os.Lstat(root); os.IsNotExist(err) {
		if err := l.create(root); err != nil {
			return err
		}
	}
	data := filepath.Join(root, "data")
	if err := l.one(root, false); err != nil {
		return err
	}
	return filepath.WalkDir(root, func(p string, _ os.DirEntry, err error) error {
		if err != nil || p == root {
			return err
		}
		rel, err := filepath.Rel(data, p)
		return errors.Join(err, l.one(p, err == nil && filepath.IsLocal(rel)))
	})
}

func (l *lock) create(root string) error {
	acl, err := l.acl(true, false)
	if err != nil {
		return err
	}
	sd, err := windows.NewSecurityDescriptor()
	if err == nil {
		err = sd.SetDACL(acl, true, false)
	}
	if err == nil {
		err = sd.SetControl(windows.SE_DACL_PROTECTED, windows.SE_DACL_PROTECTED)
	}
	if err != nil {
		return err
	}
	name, err := windows.UTF16PtrFromString(root)
	if err != nil {
		return err
	}
	sa := windows.SecurityAttributes{SecurityDescriptor: sd}
	sa.Length = uint32(unsafe.Sizeof(sa))
	return windows.CreateDirectory(name, &sa)
}

// one tek bir yolu tanıtıcısı üzerinden denetler: ad ile denetleyip ad ile değiştirmek arada değiştirilebilirdi.
func (l *lock) one(path string, writable bool) error {
	name, err := windows.UTF16PtrFromString(path)
	if err != nil {
		return err
	}
	h, err := windows.CreateFile(name, windows.READ_CONTROL|windows.WRITE_DAC|windows.WRITE_OWNER|windows.FILE_READ_ATTRIBUTES, windows.FILE_SHARE_READ|windows.FILE_SHARE_WRITE|windows.FILE_SHARE_DELETE, nil, windows.OPEN_EXISTING, windows.FILE_FLAG_BACKUP_SEMANTICS|windows.FILE_FLAG_OPEN_REPARSE_POINT, 0)
	if err != nil {
		return &os.PathError{Op: "open", Path: path, Err: err}
	}
	defer windows.CloseHandle(h)
	refuse := func(why string) error {
		return fmt.Errorf("%s %s. Someone else may have prepared it: look at it, delete it and install again", path, why)
	}
	var info windows.ByHandleFileInformation
	if err := windows.GetFileInformationByHandle(h, &info); err != nil {
		return err
	}
	dir := info.FileAttributes&windows.FILE_ATTRIBUTE_DIRECTORY != 0
	if info.FileAttributes&windows.FILE_ATTRIBUTE_REPARSE_POINT != 0 {
		return refuse("is a link to another place")
	}
	if !dir && info.NumberOfLinks > 1 {
		return refuse("is the same file as one in another place")
	}
	sd, err := windows.GetSecurityInfo(h, windows.SE_FILE_OBJECT, windows.OWNER_SECURITY_INFORMATION)
	if err != nil {
		return err
	}
	owner, _, err := sd.Owner()
	if err != nil {
		return err
	}
	known := false
	for _, t := range l.trusted {
		known = known || owner.Equals(t)
	}
	if !known {
		return refuse("does not belong to an administrator")
	}
	acl, err := l.acl(dir, writable)
	if err != nil {
		return err
	}
	return windows.SetSecurityInfo(h, windows.SE_FILE_OBJECT, windows.OWNER_SECURITY_INFORMATION|windows.DACL_SECURITY_INFORMATION|windows.PROTECTED_DACL_SECURITY_INFORMATION, l.owner, nil, acl, nil)
}
