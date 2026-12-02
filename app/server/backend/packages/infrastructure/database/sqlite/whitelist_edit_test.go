package sqlite

import "testing"

func TestWhitelistEditRollback(t *testing.T) {
	db := newTestDatabase(t)
	mustTimer(t, db.SaveWhitelistEdit("", "original", []string{"keep.test"}, false))
	_, err := db.conn.Exec(`CREATE TRIGGER reject_test_rule BEFORE INSERT ON whitelist_entry WHEN NEW.value = 'reject.test' BEGIN SELECT RAISE(ABORT, 'fixture'); END`)
	mustTimer(t, err)
	for _, oldName := range []string{"original", ""} {
		if err := db.SaveWhitelistEdit(oldName, "changed", []string{"first.test", "reject.test"}, oldName == ""); err == nil {
			t.Fatal("partial save succeeded")
		}
		if _, err := db.GetWhitelistByName("changed"); err == nil {
			t.Fatal("partial name change committed")
		}
		if len(db.timers) != 0 {
			t.Fatal("partial timer committed")
		}
		rules, err := db.GetWhitelistEntries("original")
		if err != nil || len(rules) != 1 || rules[0].Value != "keep.test" {
			t.Fatalf("original rules lost: %v %v", rules, err)
		}
	}
	mustTimer(t, db.SaveWhitelistEdit("", "temporary", []string{"first.test"}, true))
	mustTimer(t, db.SaveWhitelistEdit("temporary", "renamed", nil, false))
	wl, err := db.GetWhitelistByName("renamed")
	if err != nil || wl.Temporary == nil || wl.Temporary.DurationSeconds != 900 {
		t.Fatalf("timer lost: %v %v", wl, err)
	}
}
