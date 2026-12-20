package rpc

import (
	"bytes"
	"crypto"
	"crypto/rsa"
	"crypto/sha256"
	"crypto/x509"
	"encoding/base64"
	"encoding/pem"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"strings"

	"bigbrother_server_backend/packages/application/updates"
	"golang.org/x/sys/windows/registry"
)

func machineReleaseKey() (*rsa.PublicKey, error) {
	exe, err := os.Executable()
	if err != nil {
		return nil, err
	}
	return releaseKeyFrom(registry.LOCAL_MACHINE, "SOFTWARE\\BigBrother\\Updates", filepath.Dir(exe))
}

func releaseKeyFrom(hive registry.Key, path, install string) (*rsa.PublicKey, error) {
	k, err := registry.OpenKey(hive, path, registry.QUERY_VALUE|registry.WOW64_64KEY)
	if err == nil {
		defer k.Close()
		var raw string
		var kind uint32
		raw, kind, err = k.GetStringValue("ReleasePublicKey")
		if err == nil {
			if kind != registry.SZ {
				return nil, errors.New("expected a string release public key")
			}
			return parseReleaseKey([]byte(raw))
		}
	}
	if !errors.Is(err, registry.ErrNotExist) {
		return nil, fmt.Errorf("read machine release key: %w", err)
	}

	file := filepath.Join(install, "release-public.pem")
	info, err := os.Lstat(file)
	if err != nil {
		return nil, fmt.Errorf("read installed release key: %w", err)
	}
	if !info.Mode().IsRegular() || info.Size() > 8192 {
		return nil, errors.New("invalid installed release key file")
	}
	data, err := os.ReadFile(file)
	if err != nil {
		return nil, err
	}
	return parseReleaseKey(data)
}

func parseReleaseKey(data []byte) (*rsa.PublicKey, error) {
	data = bytes.TrimSpace(data)
	block, rest := pem.Decode(data)
	if block == nil || block.Type != "PUBLIC KEY" || len(block.Headers) != 0 || len(rest) != 0 ||
		!bytes.HasPrefix(data, []byte("-----BEGIN PUBLIC KEY-----")) || bytes.Count(data, []byte("-----BEGIN ")) != 1 {
		return nil, errors.New("invalid release public key PEM")
	}
	parsed, err := x509.ParsePKIXPublicKey(block.Bytes)
	if err != nil {
		return nil, err
	}
	key, ok := parsed.(*rsa.PublicKey)
	if !ok || key.N.BitLen() < 3072 || key.N.BitLen() > 8192 {
		return nil, errors.New("expected a 3072- to 8192-bit RSA release key")
	}
	return key, nil
}

func verifyRelease(key *rsa.PublicKey, m *updates.Manifest) error {
	if m.File != "BigBrother-"+m.Version+"-Client-Update.exe" && m.File != "BigBrother-"+m.Version+"-Client-Setup.exe" {
		return errors.New("invalid signed package name")
	}
	signatures := strings.Split(m.Signature, ".")
	if len(m.Signature) > 4096 || len(signatures) > 4 {
		return errors.New("invalid release signature list")
	}
	hash := sha256.Sum256([]byte(fmt.Sprintf("BigBrother release v1\n%s\n%s\n%d\n%s\n", m.Version, m.File, m.Size, m.SHA256)))
	trusted := false
	for _, part := range signatures {
		sig, err := base64.StdEncoding.DecodeString(part)
		if err != nil || len(sig) < 384 || len(sig) > 1024 {
			return errors.New("release signature missing or invalid")
		}
		if len(sig) == key.Size() && rsa.VerifyPKCS1v15(key, crypto.SHA256, hash[:], sig) == nil {
			trusted = true
		}
	}
	if !trusted {
		return errors.New("untrusted release signature")
	}
	return nil
}

func verifyPublication(p *updates.Publication, load func() (*rsa.PublicKey, error)) error {
	key, err := load()
	if err != nil {
		return err
	}
	for _, pkg := range []*updates.Package{&p.Package, p.LegacyBridge, p.LegacySetup, p.InventoryBridge} {
		if pkg != nil {
			if err := verifyRelease(key, &pkg.Manifest); err != nil {
				return err
			}
		}
	}
	return nil
}

type publicationSettings struct {
	hive registry.Key
	path string
}

func (s publicationSettings) verification() (bool, error) {
	k, err := registry.OpenKey(s.hive, s.path, registry.QUERY_VALUE|registry.WOW64_64KEY)
	if errors.Is(err, registry.ErrNotExist) {
		return false, nil
	}
	if err != nil {
		return false, err
	}
	defer k.Close()
	value, kind, err := k.GetIntegerValue("VerifyServerPublication")
	if errors.Is(err, registry.ErrNotExist) {
		return false, nil
	}
	if err != nil || kind != registry.DWORD || value > 1 {
		return false, errors.New("invalid publication verification setting")
	}
	return value == 1, nil
}

func (s publicationSettings) setVerification(enabled bool) error {
	k, _, err := registry.CreateKey(s.hive, s.path, registry.SET_VALUE|registry.WOW64_64KEY)
	if err != nil {
		return err
	}
	defer k.Close()
	var value uint32
	if enabled {
		value = 1
	}
	return k.SetDWordValue("VerifyServerPublication", value)
}
