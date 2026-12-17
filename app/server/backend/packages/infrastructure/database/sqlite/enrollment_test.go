package sqlite

import (
	"context"

	"testing"

	"bigbrother_server_backend/packages/domain/entity"
)

func TestEveryConnectionGetsPragmas(t *testing.T) {
	db := newTestDatabase(t)
	db.conn.SetMaxIdleConns(0)
	for range 2 {
		func() {
			for range 2 {
				conn, err := db.conn.Conn(context.Background())
				if err != nil {
					t.Fatal(err)
				}
				defer conn.Close()
				for pragma, expected := range map[string]int{"foreign_keys": 1, "busy_timeout": 5000} {
					var value int
					if err := conn.QueryRowContext(context.Background(), "PRAGMA "+pragma).Scan(&value); err != nil || value != expected {
						t.Fatalf("%s = %d, want %d: %v", pragma, value, expected, err)
					}
				}
			}
		}()
	}
}

func TestEnrollmentCollisionAndExplicitReplacement(t *testing.T) {
	db := newTestDatabase(t)
	original := entity.PendingUser{Name: "original", Addr: "first", SignPublic: "old-key"}
	if err := db.EnrollUser(original, "old-token"); err != nil {
		t.Fatal(err)
	}
	before, err := db.GetUserByName(original.Name)
	if err != nil {
		t.Fatal(err)
	}
	for _, request := range []entity.PendingUser{
		{Name: original.Name, Addr: "second", SignPublic: "new-key"},
		{Name: "renamed", Addr: original.Addr, SignPublic: "new-key"},
	} {
		if err := db.EnrollUser(request, "new-token"); err == nil {
			t.Fatal("ordinary enrollment rebound an identity")
		}
	}
	request := entity.PendingUser{Name: original.Name, Addr: "second", SignPublic: "new-key"}
	if err := db.ReplaceEnrollment(request, "replacement", *before); err != nil {
		t.Fatal(err)
	}
	if err := db.ReplaceEnrollment(original, "stale", *before); err == nil {
		t.Fatal("stale replacement succeeded")
	}
	after, err := db.GetUserByName(original.Name)
	if err != nil || after.Id != before.Id || after.SignPublic != request.SignPublic || after.Token != "replacement" || after.Addr != "second" {
		t.Fatalf("replacement lost identity or credentials: %v", err)
	}
	if _, err := db.CreateUser("other", "third"); err != nil {
		t.Fatal(err)
	}
	request.Addr = "third"
	if err := db.ReplaceEnrollment(request, "conflict", *after); err == nil {
		t.Fatal("replaced another device by address")
	}
	got, err := db.GetUserByName(original.Name)
	if err != nil || *got != *after {
		t.Fatal("failed replacement changed the existing device")
	}
}
