//go:build windows

package rpc

import (
	"database/sql"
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
	if _, err := inject.Exec("CREATE TRIGGER fail BEFORE UPDATE OF token ON user BEGIN SELECT RAISE(ABORT,'token'); END"); err != nil {
		t.Fatal(err)
	}
	store := pending.NewUserStorage()
	if err := store.Add("alice", "127.0.0.1", "key"); err != nil {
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
	if err := store.Add("alice", "127.0.0.2", "replacement"); err != nil {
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
