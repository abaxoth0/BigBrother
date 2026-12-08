package main

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"net"
	"net/netip"
	"os"
	"path/filepath"
	"time"
	"unsafe"

	"github.com/Microsoft/go-winio"
	"golang.org/x/sys/windows"
	"golang.org/x/sys/windows/registry"
	"golang.org/x/sys/windows/svc"
	"golang.org/x/sys/windows/svc/mgr"
)

const serviceName = "BigBrother Web Proxy"
const settingsPath = `SOFTWARE\BigBrother\WebProxy`

func localIdentity(create bool) (*authority, error) {
	exe, err := os.Executable()
	if err != nil {
		return nil, err
	}
	// Client Setup secures this directory for Administrators and SYSTEM
	// before provisioning the CA. Never create it in a user's profile.
	path := filepath.Join(filepath.Dir(exe), "config", "web-proxy-ca.pem")
	data, err := os.ReadFile(path)
	if err == nil {
		return decodeAuthority(data)
	}
	if !create || !os.IsNotExist(err) {
		return nil, err
	}
	ca, err := newAuthority()
	if err != nil {
		return nil, err
	}
	data, err = ca.encode()
	if err != nil {
		return nil, err
	}
	tmp, err := os.CreateTemp(filepath.Dir(path), ".proxy-ca-*")
	if err != nil {
		return nil, err
	}
	defer os.Remove(tmp.Name())
	_, err = tmp.Write(data)
	if err == nil {
		err = tmp.Sync()
	}
	closeErr := tmp.Close()
	if err = errors.Join(err, closeErr); err != nil {
		return nil, err
	}
	// A hard link publishes one complete per-machine identity without replacing one.
	if err = os.Link(tmp.Name(), path); err != nil {
		if os.IsExist(err) {
			return localIdentity(false)
		}
		return nil, err
	}
	return ca, nil
}

func setTrusted(der []byte, enable bool) error {
	storeName, _ := windows.UTF16PtrFromString("ROOT")
	store, err := windows.CertOpenStore(windows.CERT_STORE_PROV_SYSTEM_W, 0, 0, windows.CERT_SYSTEM_STORE_LOCAL_MACHINE, uintptr(unsafe.Pointer(storeName)))
	if err != nil {
		return err
	}
	defer windows.CertCloseStore(store, 0)
	cert, err := windows.CertCreateCertificateContext(windows.X509_ASN_ENCODING, &der[0], uint32(len(der)))
	if err != nil {
		return err
	}
	defer windows.CertFreeCertificateContext(cert)
	if enable {
		return windows.CertAddCertificateContextToStore(store, cert, windows.CERT_STORE_ADD_USE_EXISTING, nil)
	}
	found, err := windows.CertFindCertificateInStore(store, windows.X509_ASN_ENCODING, 0, windows.CERT_FIND_EXISTING, unsafe.Pointer(cert), nil)
	if errors.Is(err, windows.Errno(0x80092004)) {
		return nil
	}
	if err != nil {
		return err
	}
	return windows.CertDeleteCertificateFromStore(found)
}

const browserPolicy = `{"ProxyMode":"fixed_servers","ProxyServer":"127.0.0.1:28194"}`

var browsers = []string{`SOFTWARE\Policies\Microsoft\Edge`, `SOFTWARE\Policies\Google\Chrome`}

// Preserve pre-existing enterprise policies and remove only values we installed.
func configure(enable bool) error {
	settings, _, err := registry.CreateKey(registry.LOCAL_MACHINE, settingsPath, registry.ALL_ACCESS|registry.WOW64_64KEY)
	if err != nil {
		return err
	}
	defer settings.Close()
	owned, _, err := settings.GetIntegerValue("OwnedBrowserPolicies")
	if err != nil && !errors.Is(err, registry.ErrNotExist) {
		return err
	}
	if enable {
		ca, err := localIdentity(true)
		if err != nil {
			return err
		}
		previous, _, err := settings.GetBinaryValue("RootCertificate")
		if err != nil && !errors.Is(err, registry.ErrNotExist) {
			return err
		}
		if len(previous) > 0 && !bytes.Equal(previous, ca.cert.Raw) {
			return errors.New("proxy CA differs from the enrolled identity; restore the original or explicitly disable first")
		}
		if err = settings.SetBinaryValue("RootCertificate", ca.cert.Raw); err != nil {
			return err
		}
		if err = setTrusted(ca.cert.Raw, true); err != nil {
			return err
		}
	}
	for i, path := range browsers {
		bit := uint64(1) << i
		if !enable && owned&bit == 0 {
			continue
		}
		k, _, err := registry.CreateKey(registry.LOCAL_MACHINE, path, registry.QUERY_VALUE|registry.SET_VALUE|registry.WOW64_64KEY)
		if err != nil {
			return err
		}
		err = func() error {
			defer k.Close()
			val, _, err := k.GetStringValue("ProxySettings")
			if err != nil && !errors.Is(err, registry.ErrNotExist) {
				return err
			}
			if enable {
				if err == nil {
					if val != browserPolicy {
						return fmt.Errorf("existing enterprise proxy policy at %s", path)
					}
					return nil
				}
				for _, old := range []string{"ProxyMode", "ProxyServer", "ProxyPacUrl", "ProxyBypassList"} {
					_, _, existing := k.GetValue(old, nil)
					if !errors.Is(existing, registry.ErrNotExist) {
						return fmt.Errorf("existing enterprise proxy policy %s at %s", old, path)
					}
				}
				owned |= bit
				if err = settings.SetDWordValue("OwnedBrowserPolicies", uint32(owned)); err != nil {
					return err
				}
				return k.SetStringValue("ProxySettings", browserPolicy)
			}
			if owned&bit != 0 {
				if err == nil && val == browserPolicy {
					if err = k.DeleteValue("ProxySettings"); err != nil {
						return err
					}
				}
				owned &^= bit
				return settings.SetDWordValue("OwnedBrowserPolicies", uint32(owned))
			}
			return nil
		}()
		if err != nil {
			return err
		}
	}
	if enable {
		return settings.SetDWordValue("Enabled", 1)
	}
	der, _, err := settings.GetBinaryValue("RootCertificate")
	if err == nil {
		if len(der) == 0 {
			return errors.New("empty proxy root registration")
		}
		if err = setTrusted(der, false); err != nil {
			return err
		}
		if err = settings.DeleteValue("RootCertificate"); err != nil {
			return err
		}
	} else if !errors.Is(err, registry.ErrNotExist) {
		return err
	}
	return settings.SetDWordValue("Enabled", 0)
}

type firewallPolicy struct{ firewall *mgr.Service }

func (p firewallPolicy) check(ctx context.Context, host string, ip netip.Addr, port int) bool {
	ctx, cancel := context.WithTimeout(ctx, 2*time.Second)
	defer cancel()
	conn, err := winio.DialPipeContext(ctx, `\\.\pipe\BigBrother.Firewall`)
	if err != nil {
		return false
	}
	defer conn.Close()
	conn.SetDeadline(time.Now().Add(2 * time.Second))
	fd, ok := conn.(interface{ Fd() uintptr })
	var pid uint32
	if !ok || windows.GetNamedPipeServerProcessId(windows.Handle(fd.Fd()), &pid) != nil {
		return false
	}
	status, err := p.firewall.Query()
	if err != nil || status.State != svc.Running || pid == 0 || status.ProcessId != pid {
		return false
	}
	if _, err = fmt.Fprintf(conn, "CHECK_WEB_DESTINATION\n%s\n%s\n%d", host, ip.String(), port); err != nil {
		return false
	}
	var reply [32]byte
	n, err := conn.Read(reply[:])
	return err == nil && (string(reply[:n]) == "ALLOW\n" || string(reply[:n]) == "OFF\n")
}

type service struct{}

func (service) Execute(_ []string, controls <-chan svc.ChangeRequest, changes chan<- svc.Status) (bool, uint32) {
	changes <- svc.Status{State: svc.StartPending, WaitHint: 10000}
	ca, err := localIdentity(false)
	if err != nil {
		return true, 1
	}
	manager, err := mgr.Connect()
	if err != nil {
		return true, 2
	}
	defer manager.Disconnect()
	firewall, err := manager.OpenService("BigBrother Firewall")
	if err != nil {
		return true, 3
	}
	defer firewall.Close()
	listener, err := net.Listen("tcp4", listenAddress)
	if err != nil {
		return true, 4
	}
	handler := &proxy{slots: make(chan struct{}, 128), ca: ca, resolve: net.DefaultResolver.LookupNetIP, check: firewallPolicy{firewall}.check}
	server := httpServer(handler)
	done := make(chan error, 1)
	go func() { done <- server.Serve(listener) }()
	changes <- svc.Status{State: svc.Running, Accepts: svc.AcceptStop | svc.AcceptShutdown}
	for {
		select {
		case <-done:
			return true, 5
		case c := <-controls:
			switch c.Cmd {
			case svc.Interrogate:
				changes <- c.CurrentStatus
			case svc.Stop, svc.Shutdown:
				changes <- svc.Status{State: svc.StopPending}
				server.Close()
				return false, 0
			}
		}
	}
}

func main() {
	var err error
	switch {
	case len(os.Args) == 2 && os.Args[1] == "--enable":
		err = configure(true)
	case len(os.Args) == 2 && os.Args[1] == "--disable":
		err = configure(false)
	case len(os.Args) == 1:
		err = svc.Run(serviceName, service{})
	default:
		err = errors.New("expected service invocation, --enable or --disable")
	}
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
}
