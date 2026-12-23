package operators

import (
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"
	"syscall"
	"unsafe"

	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
)

const (
	groupName     = "BigBrother Operators"
	settings      = "SOFTWARE\\BigBrother\\Server"
	groupValue    = "OperatorsSID"
	serviceRights = windows.SERVICE_QUERY_STATUS | windows.SERVICE_ENUMERATE_DEPENDENTS | windows.SERVICE_START | windows.SERVICE_STOP
)

var netapi = windows.NewLazySystemDLL("netapi32.dll")

func localName(name string) (string, error) {
	computer, err := windows.ComputerName()
	if err != nil {
		return "", err
	}
	return computer + "\\" + name, nil
}

func ResolveUser(account string) (*windows.SID, error) {
	account = strings.TrimSpace(account)
	if account == "" || strings.ContainsAny(account, "\"\r\n") {
		return nil, errors.New("expected an operator account")
	}
	account = strings.TrimPrefix(account, ".\\")
	if !strings.ContainsAny(account, "\\@") {
		var err error
		account, err = localName(account)
		if err != nil {
			return nil, err
		}
	}
	sid, _, kind, err := windows.LookupSID("", account)
	if err != nil {
		return nil, err
	}
	if kind != windows.SidTypeUser {
		return nil, errors.New("the operator must be a user account")
	}
	return sid, nil
}

func registeredSID() (string, error) {
	key, err := registry.OpenKey(registry.LOCAL_MACHINE, settings, registry.QUERY_VALUE|registry.WOW64_64KEY)
	if err != nil {
		return "", err
	}
	defer key.Close()
	text, kind, err := key.GetStringValue(groupValue)
	if err != nil {
		return "", err
	}
	sid, err := windows.StringToSid(text)
	if err != nil || kind != registry.SZ || sid.String() != text || !strings.HasPrefix(text, "S-1-5-21-") {
		return "", errors.New("invalid local operator group identity")
	}
	return text, nil
}

func PipeSecurity() string {
	const admins = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;OW)"
	sid, err := registeredSID()
	if err != nil {
		return admins
	}
	// Data, attributes, READ_CONTROL and SYNCHRONIZE, excluding FILE_CREATE_PIPE_INSTANCE.
	return admins + "(A;;0x12019b;;;" + sid + ")"
}

func group(create bool) (*windows.SID, error) {
	qualified, err := localName(groupName)
	if err != nil {
		return nil, err
	}
	known, err := registeredSID()
	if err != nil && !errors.Is(err, registry.ErrNotExist) {
		return nil, err
	}
	sid, _, kind, err := windows.LookupSID("", qualified)
	if err == nil {
		if kind != windows.SidTypeAlias || sid.String() != known {
			return nil, errors.New("refusing to adopt an unrelated local group")
		}
		return sid, nil
	}
	if !create || !errors.Is(err, windows.ERROR_NONE_MAPPED) {
		return nil, err
	}

	name, _ := windows.UTF16PtrFromString(groupName)
	info := struct{ Name *uint16 }{name}
	result, _, _ := netapi.NewProc("NetLocalGroupAdd").Call(0, 0, uintptr(unsafe.Pointer(&info)), 0)
	if result != 0 {
		return nil, syscall.Errno(result)
	}
	sid, _, kind, err = windows.LookupSID("", qualified)
	if err == nil && kind != windows.SidTypeAlias {
		err = errors.New("expected a local group")
	}
	if err == nil {
		var key registry.Key
		key, _, err = registry.CreateKey(registry.LOCAL_MACHINE, settings, registry.SET_VALUE|registry.WOW64_64KEY)
		if err == nil {
			err = key.SetStringValue(groupValue, sid.String())
			key.Close()
		}
	}
	if err != nil {
		netapi.NewProc("NetLocalGroupDel").Call(0, uintptr(unsafe.Pointer(name)))
		return nil, err
	}
	return sid, nil
}

func grantService(service string, groupSID *windows.SID) error {
	sd, err := windows.GetNamedSecurityInfo(service, windows.SE_SERVICE, windows.DACL_SECURITY_INFORMATION)
	if err != nil {
		return err
	}
	old, _, err := sd.DACL()
	if err != nil || old == nil {
		return errors.New("missing service DACL")
	}
	acl, err := windows.ACLFromEntries([]windows.EXPLICIT_ACCESS{{
		AccessPermissions: serviceRights,
		AccessMode:        windows.SET_ACCESS,
		Trustee: windows.TRUSTEE{
			TrusteeForm: windows.TRUSTEE_IS_SID, TrusteeType: windows.TRUSTEE_IS_ALIAS,
			TrusteeValue: windows.TrusteeValueFromSID(groupSID),
		},
	}}, old)
	if err != nil {
		return err
	}
	return windows.SetNamedSecurityInfo(service, windows.SE_SERVICE, windows.DACL_SECURITY_INFORMATION, nil, nil, acl, nil)
}

func grantLogs(directory string, sid *windows.SID) error {
	for _, path := range []string{filepath.Dir(directory), directory} {
		info, err := os.Lstat(path)
		if err != nil || !info.IsDir() || info.Mode()&os.ModeSymlink != 0 {
			return fmt.Errorf("expected a local log directory: %s", path)
		}
	}
	sd, err := windows.SecurityDescriptorFromString("D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FRFX;;;" + sid.String() + ")")
	if err != nil {
		return err
	}
	acl, _, err := sd.DACL()
	if err != nil {
		return err
	}
	return windows.SetNamedSecurityInfo(directory, windows.SE_FILE_OBJECT,
		windows.DACL_SECURITY_INFORMATION|windows.PROTECTED_DACL_SECURITY_INFORMATION, nil, nil, acl, nil)
}

func Configure(service, logs string) error {
	sid, err := group(true)
	if err != nil {
		return err
	}
	if err = grantService(service, sid); err != nil {
		return fmt.Errorf("configure service access: %w", err)
	}
	return grantLogs(logs, sid)
}

func AddUser(account string) error {
	user, err := ResolveUser(account)
	if err != nil {
		return err
	}
	if _, err = group(false); err != nil {
		return err
	}
	name, _ := windows.UTF16PtrFromString(groupName)
	member := struct{ SID *windows.SID }{user}
	result, _, _ := netapi.NewProc("NetLocalGroupAddMembers").Call(0, uintptr(unsafe.Pointer(name)), 0, uintptr(unsafe.Pointer(&member)), 1)
	if result != 0 && syscall.Errno(result) != windows.ERROR_MEMBER_IN_ALIAS {
		return syscall.Errno(result)
	}
	return nil
}

func Remove() error {
	if _, err := registeredSID(); errors.Is(err, registry.ErrNotExist) {
		return nil
	}
	if _, err := group(false); err == nil {
		name, _ := windows.UTF16PtrFromString(groupName)
		result, _, _ := netapi.NewProc("NetLocalGroupDel").Call(0, uintptr(unsafe.Pointer(name)))
		if result != 0 {
			return syscall.Errno(result)
		}
	} else if !errors.Is(err, windows.ERROR_NONE_MAPPED) {
		return err
	}
	key, err := registry.OpenKey(registry.LOCAL_MACHINE, settings, registry.SET_VALUE|registry.WOW64_64KEY)
	if err != nil {
		return err
	}
	defer key.Close()
	return key.DeleteValue(groupValue)
}
