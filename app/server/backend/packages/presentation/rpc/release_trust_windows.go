package rpc

import (
	"crypto"
	"crypto/rsa"
	"crypto/sha256"
	"crypto/x509"
	"encoding/base64"
	"encoding/pem"
	"errors"
	"fmt"

	"bigbrother_server_backend/packages/application/updates"
	"golang.org/x/sys/windows/registry"
)

func machineReleaseKey() (*rsa.PublicKey, error) {
	k, err := registry.OpenKey(registry.LOCAL_MACHINE, `SOFTWARE\BigBrother\Updates`, registry.QUERY_VALUE|registry.WOW64_64KEY)
	if err != nil {
		return nil, errors.New("provision the machine release public key before publishing updates")
	}
	defer k.Close()
	raw, _, err := k.GetStringValue("ReleasePublicKey")
	if err != nil {
		return nil, err
	}
	block, _ := pem.Decode([]byte(raw))
	if block == nil {
		return nil, errors.New("invalid release public key PEM")
	}
	parsed, err := x509.ParsePKIXPublicKey(block.Bytes)
	if err != nil {
		return nil, err
	}
	key, ok := parsed.(*rsa.PublicKey)
	if !ok || key.N.BitLen() < 3072 {
		return nil, errors.New("expected an RSA release key of at least 3072 bits")
	}
	return key, nil
}

func verifyRelease(key *rsa.PublicKey, m *updates.Manifest) error {
	if m.File != "BigBrother-"+m.Version+"-Client-Update.exe" && m.File != "BigBrother-"+m.Version+"-Client-Setup.exe" {
		return errors.New("invalid signed package name")
	}
	sig, err := base64.StdEncoding.DecodeString(m.Signature)
	if err != nil || len(sig) != key.Size() {
		return errors.New("release signature missing or invalid")
	}
	hash := sha256.Sum256([]byte(fmt.Sprintf("BigBrother release v1\n%s\n%s\n%d\n%s\n", m.Version, m.File, m.Size, m.SHA256)))
	return rsa.VerifyPKCS1v15(key, crypto.SHA256, hash[:], sig)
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
