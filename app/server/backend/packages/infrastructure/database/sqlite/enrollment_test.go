package sqlite

import (
	"context"
	"database/sql"
	"errors"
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

func TestEnrollmentRebindAndRollback(t *testing.T) {
	db := newTestDatabase(t)
	original := entity.PendingUser{Name: "original", Addr: "first", SignPublic: "old-key"}
	if err := db.EnrollUser(original, "old-token"); err != nil {
		t.Fatal(err)
	}
	before, err := db.GetUserByName("original")
	if err != nil {
		t.Fatal(err)
	}
	next := entity.PendingUser{Name: "renamed", Addr: "first", SignPublic: "new-key"}

	for _, setup := range []string{
		"CREATE TRIGGER fail BEFORE UPDATE OF name ON user BEGIN SELECT RAISE(ABORT,'name'); END",
		"CREATE TRIGGER fail BEFORE UPDATE OF token ON user BEGIN SELECT RAISE(ABORT,'token'); END",
		`CREATE TABLE deferred_failure(user_id TEXT REFERENCES user(id) DEFERRABLE INITIALLY DEFERRED);
          CREATE TRIGGER fail AFTER UPDATE OF token ON user BEGIN INSERT INTO deferred_failure VALUES('missing'); END`,
	} {
		if _, err := db.conn.Exec(setup); err != nil {
			t.Fatal(err)
		}
		if err := db.EnrollUser(next, "new-token"); err == nil {
			t.Fatal("failed enrollment reported success")
		}
		after, err := db.GetUserByName("original")
		if err != nil || *after != *before {
			t.Fatalf("original identity changed: %v, %v", after, err)
		}
		if _, err := db.GetUserByName("renamed"); !errors.Is(err, sql.ErrNoRows) {
			t.Fatalf("partial enrollment: %v", err)
		}
		if _, err := db.conn.Exec("DROP TRIGGER fail"); err != nil {
			t.Fatal(err)
		}
	}
	if err := db.EnrollUser(next, "new-token"); err != nil {
		t.Fatal(err)
	}
	next.Addr = "second"
	next.SignPublic = ""
	if err := db.EnrollUser(next, "again"); err != nil {
		t.Fatal(err)
	}
	got, err := db.GetUserByName("renamed")
	if err != nil || got.Id != before.Id || got.Addr != "second" || got.SignPublic != "new-key" || got.Token != "again" {
		t.Fatalf("rebind: %+v %v", got, err)
	}
}
