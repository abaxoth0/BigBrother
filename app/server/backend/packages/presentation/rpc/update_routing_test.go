//go:build windows

package rpc

import (
	"encoding/json"
	"fmt"
	"io"
	"net"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"bigbrother_server_backend/packages/application/updates"
	"bigbrother_server_backend/packages/infrastructure/connection"
	"bigbrother_server_backend/packages/infrastructure/database/sqlite"
	"bigbrother_server_backend/packages/infrastructure/notification"
)

func TestMixedRoomUpdateRouting(t *testing.T) {
	db := sqlite.New(filepath.Join(t.TempDir(), "mixed-room.db"))
	if err := db.Connect(); err != nil {
		t.Fatal(err)
	}
	defer db.Disconnect()
	manager := connection.NewMemoryResidentConnectionManager()
	defer manager.Stop()
	changes := 0
	bus := notification.NewManagerWithNotifier(func(e notification.Event) {
		if e.Type == notification.ClientUpdateChanged {
			changes++
		}
	})
	backend := NewBackendHandler(db, manager, nil, bus)
	admin := NewFrontendHandler(db, manager, nil, bus)
	for _, name := range []string{"legacy", "monitor"} {
		if _, err := db.CreateUser(name, name+".test"); err != nil {
			t.Fatal(err)
		}
		if err := db.SetUserToken(name, name+"-token"); err != nil {
			t.Fatal(err)
		}
	}
	request := func(command string, args ...string) string {
		var b strings.Builder
		fmt.Fprintln(&b, command)
		for _, arg := range args {
			fmt.Fprintf(&b, "%d\n%s\n", len(arg), arg)
		}
		b.WriteByte('\n')
		return b.String()
	}
	subscribe := func(name string) func() {
		t.Helper()
		server, client := net.Pipe()
		done := make(chan struct{})
		go func() { backend.handle(server); close(done) }()
		client.SetDeadline(time.Now().Add(5 * time.Second))
		if _, err := io.WriteString(client, request("SUBSCRIBE", name, name+"-token")); err != nil {
			t.Fatal(err)
		}
		var response [4]byte
		if _, err := io.ReadFull(client, response[:]); err != nil || string(response[:]) != "OK\n\n" {
			t.Fatalf("subscribe %s: %q, %v", name, response, err)
		}
		client.SetDeadline(time.Time{})
		go io.Copy(io.Discard, client)
		return func() {
			client.Close()
			select {
			case <-done:
			case <-time.After(5 * time.Second):
				t.Fatal("subscription did not end")
			}
		}
	}
	closeLegacy := subscribe("legacy")
	defer closeLegacy()
	closeMonitor := subscribe("monitor")
	defer closeMonitor()

	// The running 3.0 client has already synchronized process settings when a release is published.
	if got := handlerResponse(t, backend, request("GET_PROCESS_BLACKLIST_STATE", "monitor", "monitor-token")); !strings.HasPrefix(got, "OK\n") {
		t.Fatal(got)
	}
	if got := handlerResponse(t, backend, request("GET_PROCESS_BLACKLIST_STATE", "legacy", "monitor-token")); !strings.HasPrefix(got, "ERROR\n") {
		t.Fatal(got)
	}

	pkg := func(version, kind, digest string) *updates.Package {
		file := "BigBrother-" + version + "-Client-" + kind + ".exe"
		return &updates.Package{Manifest: updates.Manifest{Version: version, File: file, Location: `\\school\release\BB-0123456789abcdef01234567\` + file,
			SHA256: strings.Repeat(digest, 64), Size: 8192,
			ReleaseNotes: &updates.ReleaseNotes{Version: version, Sections: []updates.ReleaseSection{{Kind: "fixed", Items: []string{"test"}}}}}}
	}
	p := updates.Publication{
		Package:         *pkg("3.10.2", "Update", "a"),
		BundleSource:    `\\school\release\test.bbupdate`,
		LegacyBridge:    pkg("2.2.1", "Update", "b"),
		LegacySetup:     pkg("3.10.2", "Setup", "c"),
		InventoryBridge: pkg("3.0.1", "Update", "d"),
	}
	sign := testReleaseSigner(t, admin, backend)
	for _, pkg := range []*updates.Package{&p.Package, p.LegacyBridge, p.LegacySetup, p.InventoryBridge} {
		sign(&pkg.Manifest)
	}
	p.PublicationFormat = 2
	data, _ := json.Marshal(p)
	publish := request("SET_CLIENT_UPDATE_BUNDLE", string(data))
	if got := handlerResponse(t, admin, publish); got != "OK\n\n" || changes != 1 {
		t.Fatalf("publish: %q, %d changes", got, changes)
	}
	primary, _ := json.Marshal(updates.Publication{Package: p.Package, BundleSource: p.BundleSource})
	if got := handlerResponse(t, admin, request("GET_CLIENT_UPDATE")); got != fmt.Sprintf("OK\n%d\n%s\n\n", len(primary), primary) {
		t.Fatalf("unexpected admin release reference: %q", got)
	}
	// An older control panel may still use the single-package command.
	for _, bad := range []struct {
		handler Handler
		query   string
	}{
		{admin, request("SET_CLIENT_UPDATE", string(data))},
		{admin, request("SET_CLIENT_UPDATE_BUNDLE", strings.Replace(string(data), p.LegacySetup.SHA256, "broken", 1))},
		{admin, request("SET_CLIENT_UPDATE_BUNDLE", "")},
		{admin, request("SET_CLIENT_UPDATE_BUNDLE", strings.Replace(string(data), p.LegacyBridge.Signature, p.Signature, 1))},
		{backend, publish},
	} {
		if got := handlerResponse(t, bad.handler, bad.query); !strings.HasPrefix(got, "ERROR\n") || changes != 1 {
			t.Fatalf("invalid publication: %q, %d changes", got, changes)
		}
	}
	for _, cmd := range []string{"GET_CLIENT_UPDATE", "GET_CLIENT_UPDATE_DETAILS", "GET_CLIENT_UPDATE_V2", "GET_CLIENT_SETUP_UPDATE"} {
		if got := handlerResponse(t, backend, request(cmd, "legacy", "wrong")); !strings.HasPrefix(got, "ERROR\n") {
			t.Fatal("unauthenticated " + cmd)
		}
	}
	assertRoute := func(t *testing.T, command, name string, want *updates.Manifest) {
		t.Helper()
		got := handlerResponse(t, backend, request(command, name, name+"-token"))
		expected := "OK\n\n"
		if want != nil {
			manifest := *want
			if command == "GET_CLIENT_UPDATE" {
				manifest.ReleaseNotes = nil
			}
			data, _ := json.Marshal(manifest)
			expected = fmt.Sprintf("OK\n%d\n%s\n\n", len(data), data)
		}
		if got != expected {
			t.Fatalf("%s for %s returned %q, want %q", command, name, got, expected)
		}
	}
	t.Run("simultaneous clients", func(t *testing.T) {
		for _, name := range []string{"legacy", "monitor"} {
			t.Run(name, func(t *testing.T) {
				t.Parallel()
				expected := &p.LegacyBridge.Manifest
				if name == "monitor" {
					expected = &p.InventoryBridge.Manifest
				}
				assertRoute(t, "GET_CLIENT_UPDATE_DETAILS", name, expected)
				assertRoute(t, "GET_CLIENT_UPDATE", name, expected)
				assertRoute(t, "GET_CLIENT_UPDATE_V2", name, &p.Manifest)
				assertRoute(t, "GET_CLIENT_SETUP_UPDATE", name, &p.LegacySetup.Manifest)
			})
		}
	})

	// A reinstalled 2.2.0 with the old identity must never see the 13-file update.
	closeMonitor()
	if got := handlerResponse(t, backend, request("GET_PROCESS_BLACKLIST_STATE", "monitor", "monitor-token")); !strings.HasPrefix(got, "OK\n") {
		t.Fatal(got)
	}
	closeNewSubscription := subscribe("monitor")
	defer closeNewSubscription()
	assertRoute(t, "GET_CLIENT_UPDATE_DETAILS", "monitor", &p.LegacyBridge.Manifest)
	if got := handlerResponse(t, backend, request("GET_PROCESS_BLACKLIST", "monitor", "monitor-token")); !strings.HasPrefix(got, "OK\n") {
		t.Fatal(got)
	}
	assertRoute(t, "GET_CLIENT_UPDATE_DETAILS", "monitor", &p.InventoryBridge.Manifest)

	if got := handlerResponse(t, admin, request("SET_CLIENT_UPDATE", "")); got != "OK\n\n" || changes != 2 {
		t.Fatalf("withdraw: %q, %d changes", got, changes)
	}
	for _, cmd := range []string{"GET_CLIENT_UPDATE", "GET_CLIENT_UPDATE_DETAILS", "GET_CLIENT_UPDATE_V2", "GET_CLIENT_SETUP_UPDATE"} {
		assertRoute(t, cmd, "legacy", nil)
		assertRoute(t, cmd, "monitor", nil)
	}

	standalone := updates.Publication{Package: p.Package, BundleSource: p.BundleSource}
	standalone.PublicationFormat = 3
	standalone.Signature = p.LegacySetup.Signature + "." + p.Signature
	data, _ = json.Marshal(standalone)
	if got := handlerResponse(t, admin, request("SET_CLIENT_UPDATE_BUNDLE", string(data))); got != "OK\n\n" || changes != 3 {
		t.Fatalf("publish standalone: %q, %d changes", got, changes)
	}
	assertRoute(t, "GET_CLIENT_UPDATE_V2", "monitor", &standalone.Manifest)
	assertRoute(t, "GET_CLIENT_UPDATE", "legacy", nil)
	standalone.Signature = p.LegacySetup.Signature + "." + p.LegacyBridge.Signature
	data, _ = json.Marshal(standalone)
	if got := handlerResponse(t, admin, request("SET_CLIENT_UPDATE_BUNDLE", string(data))); !strings.HasPrefix(got, "ERROR\n") || changes != 3 {
		t.Fatalf("accepted untrusted standalone update: %q", got)
	}
}
