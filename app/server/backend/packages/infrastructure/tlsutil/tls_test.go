package tlsutil

import (
	"bytes"
	"crypto/tls"
	"os"
	"path/filepath"
	"testing"
)

func TestLoadOrCreateCert(t *testing.T) {
	dir := t.TempDir()
	certPath := filepath.Join(dir, "server.crt")
	keyPath := filepath.Join(dir, "server.key")

	cert, err := LoadOrCreateCert(certPath, keyPath)
	if err != nil {
		t.Fatalf("LoadOrCreateCert: %v", err)
	}
	if len(cert.Certificate) == 0 {
		t.Fatal("no certificate returned")
	}

	cfg, err := ServerConfig(cert)
	if err != nil {
		t.Fatalf("ServerConfig: %v", err)
	}
	if len(cfg.Certificates) != 1 {
		t.Fatalf("expected 1 certificate in config, got %d", len(cfg.Certificates))
	}

	// Reloading from disk must yield an equivalent certificate (stable identity).
	cert2, err := LoadOrCreateCert(certPath, keyPath)
	if err != nil {
		t.Fatalf("reload: %v", err)
	}
	if string(cert.Certificate[0]) != string(cert2.Certificate[0]) {
		t.Fatal("certificate not stable across reloads")
	}
}

func TestServerConfigRejectsEmpty(t *testing.T) {
	if _, err := ServerConfig(tls.Certificate{}); err == nil {
		t.Fatal("expected error for certificate with no cert data")
	}
}

func TestEstablishedIdentityRecovery(t *testing.T) {
	for _, damage := range []string{"missing cert", "missing key", "missing pair", "corrupt", "mismatched", "unreadable"} {
		t.Run(damage, func(t *testing.T) {
			parent := t.TempDir()
			dbPath := filepath.Join(parent, "bb-server.db")
			certPath := filepath.Join(parent, "tls", "server.crt")
			keyPath := filepath.Join(parent, "tls", "server.key")
			original, err := LoadServerIdentity(dbPath)
			if err != nil {
				t.Fatal(err)
			}
			cert, err := os.ReadFile(certPath)
			if err != nil {
				t.Fatal(err)
			}
			key, err := os.ReadFile(keyPath)
			if err != nil {
				t.Fatal(err)
			}
			if err := os.WriteFile(dbPath, []byte("existing"), 0600); err != nil {
				t.Fatal(err)
			}
			switch damage {
			case "missing cert", "missing key", "missing pair":
				if damage != "missing key" {
					if err := os.Remove(certPath); err != nil {
						t.Fatal(err)
					}
				}
				if damage != "missing cert" {
					if err := os.Remove(keyPath); err != nil {
						t.Fatal(err)
					}
				}
			case "corrupt":
				if err := os.WriteFile(certPath, []byte("damaged"), 0600); err != nil {
					t.Fatal(err)
				}
			case "unreadable":
				if err := os.Remove(keyPath); err != nil {
					t.Fatal(err)
				}
				if err := os.Mkdir(keyPath, 0700); err != nil {
					t.Fatal(err)
				}
			case "mismatched":
				replacementDir := filepath.Join(parent, "tls-next")
				_, err := LoadOrCreateCert(filepath.Join(replacementDir, "server.crt"), filepath.Join(replacementDir, "server.key"))
				if err != nil {
					t.Fatal(err)
				}
				other, err := os.ReadFile(filepath.Join(replacementDir, "server.key"))
				if err != nil {
					t.Fatal(err)
				}
				if err := os.WriteFile(keyPath, other, 0600); err != nil {
					t.Fatal(err)
				}
			}
			beforeCert, _ := os.ReadFile(certPath)
			beforeKey, _ := os.ReadFile(keyPath)
			if _, err := LoadServerIdentity(dbPath); err == nil {
				t.Fatal("accepted damaged identity")
			}
			if damage != "missing pair" {
				if _, err := LoadOrCreateCert(certPath, keyPath); err == nil {
					t.Fatal("provisioned over an existing identity")
				}
			}
			afterCert, _ := os.ReadFile(certPath)
			afterKey, _ := os.ReadFile(keyPath)
			if !bytes.Equal(beforeCert, afterCert) || !bytes.Equal(beforeKey, afterKey) {
				t.Fatal("credentials were modified")
			}
			if damage == "unreadable" {
				if err := os.Remove(keyPath); err != nil {
					t.Fatal(err)
				}
			}
			if err := os.WriteFile(certPath, cert, 0600); err != nil {
				t.Fatal(err)
			}
			if err := os.WriteFile(keyPath, key, 0600); err != nil {
				t.Fatal(err)
			}
			restored, err := LoadServerIdentity(dbPath)
			if err != nil || !bytes.Equal(restored.Certificate[0], original.Certificate[0]) {
				t.Fatal("original identity was not restored", err)
			}
		})
	}
}

func TestConcurrentProvisioning(t *testing.T) {
	dbPath := filepath.Join(t.TempDir(), "bb-server.db")
	group := make(chan string, 8)
	for i := 0; i < cap(group); i++ {
		go func() {
			cert, err := LoadServerIdentity(dbPath)
			if err != nil {
				group <- err.Error()
				return
			}
			fingerprint, _ := Fingerprint(cert)
			group <- fingerprint
		}()
	}
	first := <-group
	if len(first) != 64 {
		t.Fatal(first)
	}
	for i := 1; i < cap(group); i++ {
		if got := <-group; got != first {
			t.Fatalf("inconsistent provisioning: %s vs %s", first, got)
		}
	}
}
