package tlsutil

import (
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/sha256"
	"crypto/tls"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/hex"
	"encoding/pem"
	"fmt"
	"math/big"
	"net"
	"os"
	"path/filepath"
	"strings"
	"time"
)

// LoadServerIdentity runs before SQLite opens or creates the active database.
func LoadServerIdentity(dbPath string) (tls.Certificate, error) {
	dir := filepath.Join(filepath.Dir(dbPath), "tls")
	certPath, keyPath := filepath.Join(dir, "server.crt"), filepath.Join(dir, "server.key")
	if _, err := os.Stat(dbPath); os.IsNotExist(err) {
		return LoadOrCreateCert(certPath, keyPath)
	} else if err != nil {
		return tls.Certificate{}, err
	}
	return tls.LoadX509KeyPair(certPath, keyPath)
}

// LoadOrCreateCert returns a server TLS certificate, generating a long-lived
// self-signed one if none exists yet. The private key is written with
// owner-only permissions.
func LoadOrCreateCert(certPath, keyPath string) (tls.Certificate, error) {
	return provision(certPath, keyPath, writeNewPair)
}

// MigratePair stages and validates a complete legacy identity before publishing it.
func MigratePair(sourceDir, dir string) error {
	_, err := provision(filepath.Join(dir, "server.crt"), filepath.Join(dir, "server.key"), func(cert, key string) error {
		for _, dest := range []string{cert, key} {
			data, err := os.ReadFile(filepath.Join(sourceDir, filepath.Base(dest)))
			if err != nil {
				return err
			}
			if err := writeCredential(dest, data); err != nil {
				return err
			}
		}
		return nil
	})
	return err
}

func provision(certPath, keyPath string, populate func(string, string) error) (tls.Certificate, error) {
	_, certErr := os.Lstat(certPath)
	_, keyErr := os.Lstat(keyPath)
	if !os.IsNotExist(certErr) || !os.IsNotExist(keyErr) {
		cert, err := tls.LoadX509KeyPair(certPath, keyPath)
		if err != nil {
			return tls.Certificate{}, fmt.Errorf("restore the existing TLS certificate and matching private key: %w", err)
		}
		return cert, nil
	}
	dir := filepath.Dir(certPath)
	if dir != filepath.Dir(keyPath) || dir == "." {
		return tls.Certificate{}, fmt.Errorf("TLS provisioning requires a dedicated identity directory")
	}
	if err := os.MkdirAll(filepath.Dir(dir), 0700); err != nil {
		return tls.Certificate{}, err
	}
	stage, err := os.MkdirTemp(filepath.Dir(dir), ".tls-stage-")
	if err != nil {
		return tls.Certificate{}, err
	}
	defer os.RemoveAll(stage)
	stagedCert := filepath.Join(stage, filepath.Base(certPath))
	stagedKey := filepath.Join(stage, filepath.Base(keyPath))
	if err := populate(stagedCert, stagedKey); err != nil {
		return tls.Certificate{}, err
	}
	cert, err := tls.LoadX509KeyPair(stagedCert, stagedKey)
	if err != nil {
		return tls.Certificate{}, err
	}
	// Older installers created an empty TLS directory. Remove only an empty directory.
	if info, err := os.Lstat(dir); err == nil && info.IsDir() {
		if err := os.Remove(dir); err != nil {
			if existing, readErr := tls.LoadX509KeyPair(certPath, keyPath); readErr == nil {
				return existing, nil
			}
			if !os.IsNotExist(err) {
				return tls.Certificate{}, err
			}
		}
	} else if err == nil || !os.IsNotExist(err) {
		return tls.Certificate{}, fmt.Errorf("cannot provision TLS directory %s", dir)
	}
	if err := os.Rename(stage, dir); err != nil {
		if existing, readErr := tls.LoadX509KeyPair(certPath, keyPath); readErr == nil {
			return existing, nil
		}
		return tls.Certificate{}, err
	}
	return cert, nil
}

func writeNewPair(certPath, keyPath string) error {
	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		return err
	}

	serial, err := rand.Int(rand.Reader, new(big.Int).Lsh(big.NewInt(1), 128))
	if err != nil {
		return err
	}

	now := time.Now()
	tmpl := x509.Certificate{
		SerialNumber:          serial,
		Subject:               pkix.Name{CommonName: "BigBrother Server"},
		NotBefore:             now.Add(-time.Hour),
		NotAfter:              now.AddDate(10, 0, 0),
		KeyUsage:              x509.KeyUsageDigitalSignature | x509.KeyUsageKeyEncipherment,
		ExtKeyUsage:           []x509.ExtKeyUsage{x509.ExtKeyUsageServerAuth},
		BasicConstraintsValid: true,
		DNSNames:              []string{"localhost"},
		IPAddresses:           []net.IP{net.ParseIP("127.0.0.1")},
	}
	if ip := localIPv4(); ip != nil {
		tmpl.IPAddresses = append(tmpl.IPAddresses, ip)
	}

	der, err := x509.CreateCertificate(rand.Reader, &tmpl, &tmpl, &key.PublicKey, key)
	if err != nil {
		return err
	}

	certPEM := pem.EncodeToMemory(&pem.Block{Type: "CERTIFICATE", Bytes: der})
	keyDER, err := x509.MarshalECPrivateKey(key)
	if err != nil {
		return err
	}
	keyPEM := pem.EncodeToMemory(&pem.Block{Type: "EC PRIVATE KEY", Bytes: keyDER})

	if err := writeCredential(certPath, certPEM); err != nil {
		return err
	}
	if err := writeCredential(keyPath, keyPEM); err != nil {
		return err
	}

	return nil
}

func writeCredential(path string, data []byte) error {
	file, err := os.OpenFile(path, os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		return err
	}
	if _, err := file.Write(data); err != nil {
		file.Close()
		return err
	}
	if err := file.Sync(); err != nil {
		file.Close()
		return err
	}
	return file.Close()
}

func localIPv4() net.IP {
	ifaces, err := net.Interfaces()
	if err != nil {
		return nil
	}
	for _, ifc := range ifaces {
		if ifc.Flags&net.FlagUp == 0 || ifc.Flags&net.FlagLoopback != 0 {
			continue
		}
		addrs, err := ifc.Addrs()
		if err != nil {
			continue
		}
		for _, addr := range addrs {
			if ipnet, ok := addr.(*net.IPNet); ok {
				if ip4 := ipnet.IP.To4(); ip4 != nil {
					return ip4
				}
			}
		}
	}
	return nil
}

// ServerConfig builds a *tls.Config for the TCP listener.
func ServerConfig(cert tls.Certificate) (*tls.Config, error) {
	if cert.Certificate == nil {
		return nil, fmt.Errorf("empty server certificate")
	}
	return &tls.Config{
		Certificates: []tls.Certificate{cert},
		MinVersion:   tls.VersionTLS12,
	}, nil
}

// Fingerprint identifies the leaf certificate actually configured on the listener.
func Fingerprint(cert tls.Certificate) (string, error) {
	if len(cert.Certificate) == 0 {
		return "", fmt.Errorf("empty server certificate")
	}
	digest := sha256.Sum256(cert.Certificate[0])
	return strings.ToUpper(hex.EncodeToString(digest[:])), nil
}
