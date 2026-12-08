//go:build windows

package rpc

import (
	"bigbrother_server_backend/packages/infrastructure/connection"
	"database/sql"
	"fmt"
	"path/filepath"
	"strings"
	"testing"

	"bigbrother_server_backend/packages/infrastructure/database/sqlite"
	"bigbrother_server_backend/packages/infrastructure/notification"
	"bigbrother_server_backend/packages/infrastructure/pending"
)

func TestApproveRetriesFailedEnrollment(t *testing.T) {
	path := filepath.Join(t.TempDir(), "approval.db")
	db := sqlite.New(path)
	if err := db.Connect(); err != nil {
		t.Fatal(err)
	}
	defer db.Disconnect()
	inject, err := sql.Open("sqlite3", path)
	if err != nil {
		t.Fatal(err)
	}
	defer inject.Close()
	if _, err := inject.Exec("CREATE TRIGGER fail BEFORE INSERT ON user BEGIN SELECT RAISE(ABORT,'token'); END"); err != nil {
		t.Fatal(err)
	}
	store := pending.NewUserStorage()
	if err := store.Add("alice", "127.0.0.1", "192.0.2.1", "key"); err != nil {
		t.Fatal(err)
	}
	events := make(chan notification.Event, 2)
	bus := notification.NewManagerWithNotifier(func(event notification.Event) { events <- event })
	frontend := NewFrontendHandler(db, nil, store, bus)
	id := store.GetAll()[0].RegistrationID
	details := handlerResponse(t, frontend, "GET_PENDING\n16\nregistration-ids\n\n")
	if !strings.Contains(details, id) {
		t.Fatalf("request ID missing from details: %q", details)
	}
	request := "APPROVE\n5\nalice\n36\n" + id + "\n\n"
	if response := handlerResponse(t, frontend, request); !strings.HasPrefix(response, "ERROR\n") {
		t.Fatalf("expected failure: %q", response)
	}
	if len(events) != 0 {
		t.Fatal("failed approval published an event")
	}
	if _, err := inject.Exec("DROP TRIGGER fail"); err != nil {
		t.Fatal(err)
	}
	if response := handlerResponse(t, frontend, request); response != "OK\n\n" {
		t.Fatalf("retry failed: %q", response)
	}
	user, err := db.GetUserByName("alice")
	if err != nil || user.Token == "" || user.SignPublic != "key" || len(store.GetAll()) != 0 {
		t.Fatal("approval did not commit identity and clear pending registration")
	}
	select {
	case event := <-events:
		if event.Type != notification.UserApproved {
			t.Fatalf("unexpected event: %v", event.Type)
		}
	default:
		t.Fatal("missing approval event")
	}
	if err := store.Add("alice", "127.0.0.2", "192.0.2.2", "replacement"); err != nil {
		t.Fatal(err)
	}
	for _, op := range []string{"APPROVE", "REJECT"} {
		stale := op + "\n5\nalice\n36\n" + id + "\n\n"
		if response := handlerResponse(t, frontend, stale); !strings.HasPrefix(response, "ERROR\n") {
			t.Fatalf("stale %s accepted: %q", op, response)
		}
	}
	if got := store.GetAll(); len(got) != 1 || got[0].SignPublic != "replacement" {
		t.Fatal("replacement registration lost")
	}
	if response := handlerResponse(t, frontend, "REJECT\n5\nalice\n\n"); response != "OK\n\n" {
		t.Fatalf("legacy rejection: %q", response)
	}

}

func TestIdentityReviewAndReplacement(t *testing.T) {
	db := sqlite.New(filepath.Join(t.TempDir(), "review.db"))
	if err := db.Connect(); err != nil {
		t.Fatal(err)
	}
	defer db.Disconnect()
	store := pending.NewUserStorage()
	manager := connection.NewMemoryResidentConnectionManager()
	defer manager.Stop()
	bus := notification.NewManager()
	backend := NewBackendHandler(db, manager, store, bus)
	frontend := NewFrontendHandler(db, manager, store, bus)
	key, _ := makeTestPoint(t)
	if response := handlerResponse(t, backend, fmt.Sprintf("REGISTER\n5\nalice\n9\n192.0.2.2\n%d\n%s\n\n", len(key), key)); response != "OK\n\n" {
		t.Fatal(response)
	}
	request := store.GetAll()[0]
	if request.ObservedAddr == request.Addr || request.ObservedAddr == "" {
		t.Fatal("peer replaced with reported address")
	}
	review := handlerResponse(t, frontend, "GET_PENDING\n16\nidentity-details\n\n")
	for _, value := range []string{request.RegistrationID, request.ObservedAddr, request.Addr, keyFingerprint(key)} {
		if !strings.Contains(review, value) {
			t.Fatalf("review missing %q", value)
		}
	}
	if _, err := db.CreateUser("alice", "old"); err != nil {
		t.Fatal(err)
	}
	if _, err := frontend.ApproveUser("alice", request.RegistrationID); err == nil {
		t.Fatal("ordinary approval replaced existing device")
	}
	user, _ := db.GetUserByName("alice")
	manager.NewConnection(user)
	if err := frontend.replaceRegistration("alice", request.RegistrationID, "stale"); err == nil {
		t.Fatal("stale identity accepted")
	}
	if err := frontend.replaceRegistration("alice", "stale", enrollmentRevision(user)); err == nil {
		t.Fatal("stale request accepted")
	}
	if preview := handlerResponse(t, frontend, "GET_REPLACEMENT_TARGET\n5\nalice\n\n"); !strings.Contains(preview, enrollmentRevision(user)) {
		t.Fatal(preview)
	}
	command := fmt.Sprintf("REPLACE_REGISTRATION\n5\nalice\n36\n%s\n64\n%s\n\n", request.RegistrationID, enrollmentRevision(user))
	if response := handlerResponse(t, frontend, command); response != "OK\n\n" {
		t.Fatal(response)
	}
	if _, err := manager.GetConnection("alice"); err == nil {
		t.Fatal("old session survived replacement")
	}
	updated, err := db.GetUserByName("alice")
	if err != nil || updated.SignPublic != key || updated.Token == "" || updated.Addr != request.Addr || updated.Id != user.Id {
		t.Fatal("incorrect replacement")
	}
}

func TestEnrollmentWithoutReportedAddress(t *testing.T) {
	store := pending.NewUserStorage()
	backend := NewBackendHandler(nil, nil, store, notification.NewManager())
	if response := handlerResponse(t, backend, "REGISTER\n6\nlegacy\n\n"); response != "OK\n\n" {
		t.Fatal(response)
	}
	user := store.GetAll()[0]
	if user.Addr != "" || user.EnrollmentAddress() == "" || user.EnrollmentAddress() != user.ObservedAddr {
		t.Fatal("missing claim was attributed to the device")
	}
	for _, request := range []string{"REGISTER\n3\nbad\n3\nfoo\n\n", "REGISTER\n3\nbad\n0\n\n3\nbad\n\n"} {
		if response := handlerResponse(t, backend, request); !strings.HasPrefix(response, "ERROR\n") {
			t.Fatal(response)
		}
	}
	if len(store.GetAll()) != 1 {
		t.Fatal("invalid rows entered the queue")
	}
}
