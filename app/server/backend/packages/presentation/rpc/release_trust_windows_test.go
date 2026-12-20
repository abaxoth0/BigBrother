package rpc

import (
	"crypto/rand"
	"crypto/rsa"
	"crypto/x509"
	"encoding/pem"
	"os"
	"path/filepath"
	"strings"
	"testing"

	"golang.org/x/sys/windows/registry"
)

func TestInstalledReleaseKey(t *testing.T) {
	root := t.TempDir()
	path := "Software\\BigBrother-Release-Test-" + rand.Text()
	load := func() (*rsa.PublicKey, error) { return releaseKeyFrom(registry.CURRENT_USER, path, root) }
	if _, err := load(); err == nil {
		t.Fatal("missing release key accepted")
	}

	private, err := rsa.GenerateKey(rand.Reader, 3072)
	if err != nil {
		t.Fatal(err)
	}
	der, err := x509.MarshalPKIXPublicKey(&private.PublicKey)
	if err != nil {
		t.Fatal(err)
	}
	valid := string(pem.EncodeToMemory(&pem.Block{Type: "PUBLIC KEY", Bytes: der}))
	file := filepath.Join(root, "release-public.pem")
	write := func(s string) {
		t.Helper()
		if err := os.WriteFile(file, []byte(s), 0600); err != nil {
			t.Fatal(err)
		}
	}
	check := func() {
		t.Helper()
		if got, err := load(); err != nil || !got.Equal(&private.PublicKey) {
			t.Fatalf("expected trusted release key, got %v", err)
		}
	}
	write(strings.ReplaceAll(valid, "\n", "\r\n"))
	check()

	settings, exists, err := registry.CreateKey(registry.CURRENT_USER, path, registry.ALL_ACCESS|registry.WOW64_64KEY)
	if err != nil || exists {
		t.Fatalf("cannot create test registry key: %v", err)
	}
	defer registry.DeleteKey(registry.CURRENT_USER, path)
	defer settings.Close()
	check()
	if err := settings.SetDWordValue("ReleasePublicKey", 1); err != nil {
		t.Fatal(err)
	}
	if _, err := load(); err == nil {
		t.Fatal("ignored non-string registry value")
	}
	for _, invalid := range []string{"", "bad key", valid + valid} {
		if err := settings.SetStringValue("ReleasePublicKey", invalid); err != nil {
			t.Fatal(err)
		}
		if _, err := load(); err == nil {
			t.Fatal("fell back to installed file despite invalid registry value")
		}
	}
	if err := settings.SetStringValue("ReleasePublicKey", valid); err != nil {
		t.Fatal(err)
	}
	write("bad file")
	check()
	if err := settings.DeleteValue("ReleasePublicKey"); err != nil {
		t.Fatal(err)
	}
	if _, err := load(); err == nil {
		t.Fatal("accepted invalid installed key")
	}
	weak, err := rsa.GenerateKey(rand.Reader, 2048)
	if err != nil {
		t.Fatal(err)
	}
	short, err := x509.MarshalPKIXPublicKey(&weak.PublicKey)
	if err != nil {
		t.Fatal(err)
	}
	write(string(pem.EncodeToMemory(&pem.Block{Type: "PUBLIC KEY", Bytes: short})))
	if _, err := load(); err == nil {
		t.Fatal("accepted weak installed key")
	}
}

func TestOperatorPublicationVerification(t *testing.T) {
	path := "Software\\BigBrother-Verification-Test-" + rand.Text()
	defer registry.DeleteKey(registry.CURRENT_USER, path)
	h := NewFrontendHandler(nil, nil, nil, nil)
	h.publication = publicationSettings{registry.CURRENT_USER, path}
	const get = "GET_PUBLICATION_VERIFICATION\n\n"
	const set = "SET_PUBLICATION_VERIFICATION\n"
	if got := handlerResponse(t, h, get); got != "OK\n1\n0\n\n" {
		t.Fatal(got)
	}
	for _, value := range []string{"1", "0"} {
		if got := handlerResponse(t, h, set+"1\n"+value+"\n\n"); got != "OK\n\n" {
			t.Fatal(got)
		}
		for _, args := range []string{"\n", "1\n2\n\n", "1\n0\n1\n1\n\n"} {
			if got := handlerResponse(t, h, set+args); !strings.HasPrefix(got, "ERROR\n") {
				t.Fatal(got)
			}
		}
		if got := handlerResponse(t, h, get); got != "OK\n1\n"+value+"\n\n" {
			t.Fatal(got)
		}
	}
	remote := NewBackendHandler(nil, nil, nil, nil)
	if got := handlerResponse(t, remote, set+"1\n1\n\n"); !strings.HasPrefix(got, "ERROR\n") {
		t.Fatal("remote clients must not change server verification")
	}
}
