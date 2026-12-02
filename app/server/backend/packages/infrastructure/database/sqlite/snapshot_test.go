package sqlite

import (
	"fmt"
	"path/filepath"
	"testing"
	"time"

	whitelist "bigbrother_server_backend/packages/application/whitelist"
	"bigbrother_server_backend/packages/domain/entity"
)

func TestCachedRevisionTracksEditsAndTimerDeadline(t *testing.T) {
	db, advance := timerDatabase(t)
	mustTimer(t, db.CreateTemporaryWhitelist("lesson", 10, false))
	mustTimer(t, db.ReplaceWhitelistEntries([]string{"example.org"}, "lesson"))
	check := func(values ...string) {
		t.Helper()
		var entries []*entity.WhitelistEntry
		for _, v := range values {
			entries = append(entries, &entity.WhitelistEntry{Value: v})
		}
		want := whitelist.Revision(entries)
		for range 2 {
			got, err := db.GetWhitelistRevision()
			if err != nil || got != want {
				t.Fatalf("revision for %v = %s, %v", values, got, err)
			}
		}
	}
	check()
	mustTimer(t, db.SetWhitelistActive("lesson", true))
	check("example.org")
	mustTimer(t, db.AddWhitelistEntry("other.org", "lesson"))
	check("example.org", "other.org")
	mustTimer(t, db.UpdateWhitelistEntry("other.org", "test.org", "lesson"))
	check("example.org", "test.org")
	mustTimer(t, db.DeleteWhitelistEntry("test.org", "lesson"))
	check("example.org")
	advance(10 * time.Second)
	check()
	mustTimer(t, db.ResetWhitelistTimers([]string{"lesson"}))
	check("example.org")
	mustTimer(t, db.SaveWhitelistEdit("lesson", "lesson", []string{"new.org"}, false))
	check("new.org")
	mustTimer(t, db.SaveWhitelistPreset("lesson-only", []string{"lesson"}, false))
	mustTimer(t, db.SetWhitelistActive("lesson", false))
	check()
	_, err := db.LoadWhitelistPreset("lesson-only")
	mustTimer(t, err)
	check("new.org")
	mustTimer(t, db.DeleteWhitelist("lesson"))
	check()
}

func TestMetadataCountsParsedAndInheritedEntries(t *testing.T) {
	db := newTestDatabase(t)
	mustTimer(t, db.CreateWhitelist("base", ""))
	id, err := db.GetWhitelistID("base")
	mustTimer(t, err)
	mustTimer(t, db.CreateWhitelist("child", id))
	mustTimer(t, db.ReplaceWhitelistEntries([]string{"", "# comment", "[1]", "HOST.org", "host.org", "999.1.1.1", "bad_name", "[0]!host.org:{80|443}", "host.org:65536", "host.org:2-1"}, "base"))
	mustTimer(t, db.ReplaceWhitelistEntries([]string{"[4]", "*.local", "local:22", "\"a_b*\"", "1.1.1.1:0", " ; ignored"}, "child"))
	snapshot, err := db.GetWhitelistSnapshot(false)
	mustTimer(t, err)
	for _, row := range whitelist.Details(snapshot) {
		want := map[string]int{"base": 3, "child": 7}[row.Name]
		if row.EntryCount != want {
			t.Fatalf("%s count = %d, want %d", row.Name, row.EntryCount, want)
		}
	}
}

func TestCompositionUsesOneCommittedState(t *testing.T) {
	db := newTestDatabase(t)
	for _, name := range []string{"a", "b"} {
		mustTimer(t, db.CreateWhitelist(name, ""))
		mustTimer(t, db.SetWhitelistActive(name, true))
		mustTimer(t, db.ReplaceWhitelistEntries([]string{"one.org"}, name))
	}
	done := make(chan error, 1)
	go func() {
		for i := 0; i < 80; i++ {
			if _, err := db.conn.Exec("UPDATE whitelist_entry SET value = ?", []string{"two.org", "one.org"}[i%2]); err != nil {
				done <- err
				return
			}
		}
		done <- nil
	}()
	for range 80 {
		composed, err := whitelist.Compose(db)
		if err != nil || len(composed.Entries) != 1 || len(composed.Entries[0].Sources) != 2 {
			t.Fatalf("inconsistent read: %+v, %v", composed, err)
		}
	}
	if err := <-done; err != nil {
		t.Fatal(err)
	}
}

func BenchmarkPolicyRefresh(b *testing.B) {
	for _, size := range []int{1, 25, 100} {
		db := New(filepath.Join(b.TempDir(), "bench.db"))
		if err := db.Connect(); err != nil {
			b.Fatal(err)
		}
		b.Cleanup(func() { db.Disconnect() })
		parent := ""
		for i := 0; i < size; i++ {
			name := fmt.Sprintf("list-%d", i)
			if err := db.CreateWhitelist(name, parent); err != nil {
				b.Fatal(err)
			}
			if i == 0 {
				var err error
				parent, err = db.GetWhitelistID(name)
				if err != nil {
					b.Fatal(err)
				}
			}
			if err := db.ReplaceWhitelistEntries([]string{"# notes", "[10]", "example.org", "!private.org", "example.org:443"}, name); err != nil {
				b.Fatal(err)
			}
			if err := db.SetWhitelistActive(name, true); err != nil {
				b.Fatal(err)
			}
		}
		b.Run(fmt.Sprintf("%d/legacy", size), func(b *testing.B) {
			for b.Loop() {
				lists, err := db.GetWhitelists()
				if err != nil {
					b.Fatal(err)
				}
				for _, list := range lists {
					if _, err = db.GetWhitelistEntries(list.Name); err != nil {
						b.Fatal(err)
					}
				}
			}
		})
		b.Run(fmt.Sprintf("%d/batched", size), func(b *testing.B) {
			for b.Loop() {
				s, err := db.GetWhitelistSnapshot(false)
				if err != nil {
					b.Fatal(err)
				}
				whitelist.Details(s)
			}
		})
	}
}
