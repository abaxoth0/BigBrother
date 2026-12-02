package sqlite

import (
	"bigbrother_server_backend/packages/common/log"
	"bigbrother_server_backend/packages/domain/entity"
	dbcommon "bigbrother_server_backend/packages/infrastructure/database/common"
	"database/sql"
	"errors"
	"fmt"
	"slices"
	"strings"
	"time"

	"github.com/abaxoth0/Ain/common"
	"github.com/google/uuid"
	_ "github.com/ncruces/go-sqlite3/driver"
)

func (db *Database) CreateWhitelist(name string, parentID string) error {
	parentID = strings.Trim(parentID, " \n\r")

	_, err := db.conn.Exec(
		"INSERT INTO whitelist (id, name, parent_id) VALUES (?, ?, ?)",
		uuid.New(), name, common.Ternary(parentID == "", nil, any(parentID)),
	)
	if err != nil {
		return err
	}

	db.policyGeneration.Add(1)
	return nil
}

func (db *Database) GetWhitelists() ([]*entity.Whitelist, error) {
	db.timerMu.Lock()
	defer db.timerMu.Unlock()
	return db.readWhitelistRows(db.conn.Query, db.now())
}

func (db *Database) readWhitelistRows(query func(string, ...any) (*sql.Rows, error), now time.Time) ([]*entity.Whitelist, error) {
	rows, err := query(`SELECT id, name, parent_id, is_active FROM whitelist`)
	if err != nil {
		return nil, err
	}

	defer rows.Close()
	wls := []*entity.Whitelist{}
	for rows.Next() {
		wl := new(entity.Whitelist)
		var parentID sql.NullString
		if err := rows.Scan(&wl.ID, &wl.Name, &parentID, &wl.IsActive); err != nil {
			return nil, err
		}
		if parentID.Valid {
			wl.ParentID = parentID.String
		}
		db.applyWhitelistTimer(wl, now)
		wls = append(wls, wl)
	}
	if err = rows.Err(); err != nil {
		return nil, err
	}

	if log.DiagnosticsEnabled {
		dbcommon.Log.Trace("Getting whitelists: OK", nil)
	}

	return wls, nil
}

var whitelistProperties = []string{"id", "name"}

func (db *Database) getWhitelistBy(property string, value string) (*entity.Whitelist, error) {
	db.timerMu.Lock()
	defer db.timerMu.Unlock()
	if log.DiagnosticsEnabled {
		dbcommon.Log.Trace("Getting whitelist \""+value+"\"...", nil)
	}

	if !slices.Contains(whitelistProperties, property) {
		return nil, errors.New("invalid whitelist property: " + property)
	}

	row := db.conn.QueryRow("SELECT id, name, parent_id, is_active FROM whitelist WHERE "+property+" = ?", value)
	if err := row.Err(); err != nil {
		return nil, err
	}

	wl := new(entity.Whitelist)
	var parentID sql.NullString

	if err := row.Scan(&wl.ID, &wl.Name, &parentID, &wl.IsActive); err != nil {
		return nil, err
	}
	if parentID.Valid {
		wl.ParentID = parentID.String
	}

	if log.DiagnosticsEnabled {
		dbcommon.Log.Trace("Getting whitelist \""+value+"\": OK", nil)
	}

	db.applyWhitelistTimer(wl, db.now())
	return wl, nil
}

func (db *Database) GetWhitelistByName(name string) (*entity.Whitelist, error) {
	return db.getWhitelistBy("name", name)
}

func (db *Database) GetWhitelistByID(id string) (*entity.Whitelist, error) {
	return db.getWhitelistBy("id", id)
}

func (db *Database) GetWhitelistID(whitelistName string) (string, error) {
	if log.DiagnosticsEnabled {
		dbcommon.Log.Trace("Getting ID of whitelist \""+whitelistName+"\"...", nil)
	}

	row := db.conn.QueryRow("SELECT id FROM whitelist WHERE name = ?", whitelistName)
	if err := row.Err(); err != nil {
		return "", err
	}

	var id string
	if err := row.Scan(&id); err != nil {
		return "", err
	}

	if log.DiagnosticsEnabled {
		dbcommon.Log.Trace("Getting ID of whitelist \""+whitelistName+"\": OK", nil)
	}

	return id, nil
}

func (db *Database) getWhitelistEntryByValue(value string, whitelistID string) (string, error) {
	if log.DiagnosticsEnabled {
		dbcommon.Log.Trace("Getting entry of whitelist \""+whitelistID+"\" with value \""+value+"\"...", nil)
	}

	row := db.conn.QueryRow(
		"SELECT id FROM whitelist_entry WHERE value = ? AND whitelist_id = ?",
		value, whitelistID,
	)
	if err := row.Err(); err != nil {
		return "", err
	}

	var id string
	if err := row.Scan(&id); err != nil {
		return "", err
	}

	if log.DiagnosticsEnabled {
		dbcommon.Log.Trace("Getting entry of whitelist \""+whitelistID+"\" with value \""+value+"\": OK", nil)
	}

	return id, nil
}

func (db *Database) WhitelistEntryExists(value string, whitelistID string) (bool, error) {
	_, err := db.getWhitelistEntryByValue(value, whitelistID)
	if !errors.Is(err, sql.ErrNoRows) {
		if err != nil {
			return false, err
		}
		return true, nil
	}
	return false, nil
}

func (db *Database) ChangeWhitelistName(name string, newName string) error {
	if _, err := db.GetWhitelistByName(name); err != nil {
		return err
	}

	dbcommon.Log.Info("Chaning whitelist name [\""+name+"\" -> \""+newName+"\"]...", nil)

	if _, err := db.conn.Exec("UPDATE whitelist SET name = ? WHERE name = ?", newName, name); err != nil {
		return err
	}

	dbcommon.Log.Info("Chaning whitelist name [\""+name+"\" -> \""+newName+"\"]: OK", nil)

	db.policyGeneration.Add(1)
	return nil
}

func (db *Database) DeleteWhitelist(name string) error {
	db.timerMu.Lock()
	defer db.timerMu.Unlock()
	var id string
	if err := db.conn.QueryRow("SELECT id FROM whitelist WHERE name = ?", name).Scan(&id); err != nil {
		return err
	}
	tx, err := db.conn.Begin()
	if err != nil {
		return err
	}
	defer tx.Rollback()
	if err := deleteWhitelist(tx, id); err != nil {
		return err
	}
	if err := tx.Commit(); err != nil {
		return err
	}
	delete(db.timers, id)
	db.policyGeneration.Add(1)
	return nil
}

func (db *Database) GetWhitelistEntries(name string) ([]*entity.WhitelistEntry, error) {
	if log.DiagnosticsEnabled {
		dbcommon.Log.Trace("Getting entries of whitelist \""+name+"\"...", nil)
	}

	wl, err := db.GetWhitelistByName(name)
	if err != nil {
		return nil, err
	}

	rows, err := db.conn.Query(
		`SELECT id, value, whitelist_id FROM whitelist_entry WHERE whitelist_id = ? OR whitelist_id = ?
        ORDER BY CASE WHEN whitelist_id = ? THEN 0 ELSE 1 END, position, rowid`,
		wl.ID, wl.ParentID, wl.ID,
	)
	if err != nil {
		return nil, err
	}

	defer rows.Close()
	entries := []*entity.WhitelistEntry{}
	for rows.Next() {
		entry := new(entity.WhitelistEntry)
		if err := rows.Scan(&entry.ID, &entry.Value, &entry.WhitelistID); err != nil {
			return nil, err
		}
		entries = append(entries, entry)
	}
	if err = rows.Err(); err != nil {
		return nil, err
	}

	if log.DiagnosticsEnabled {
		dbcommon.Log.Trace("Getting entries of whitelist \""+name+"\": OK", nil)
	}

	return entries, nil
}

func (db *Database) AddWhitelistEntry(value string, wlName string) error {
	wlID, err := db.GetWhitelistID(wlName)
	if err != nil {
		return err
	}
	ok, err := db.WhitelistEntryExists(value, wlID)
	if err != nil {
		return err
	}
	if ok {
		return fmt.Errorf("Whitelist \"%s\" already have entry with value \"%s\"", wlName, value)
	}

	if log.DiagnosticsEnabled {
		dbcommon.Log.Trace("Adding entry \""+value+"\" in whitelist \""+wlName+"\"...", nil)
	}

	_, err = db.conn.Exec(
		"INSERT INTO whitelist_entry (id, value, whitelist_id, position) SELECT ?, ?, ?, COALESCE(MAX(position), -1) + 1 FROM whitelist_entry WHERE whitelist_id = ?",
		uuid.New(), value, wlID, wlID,
	)
	if err != nil {
		return err
	}

	if log.DiagnosticsEnabled {
		dbcommon.Log.Trace("Adding entry \""+value+"\" in whitelist \""+wlName+"\": OK", nil)
	}

	db.policyGeneration.Add(1)
	return nil
}

func (db *Database) UpdateWhitelistEntry(value string, newValue string, wlName string) error {
	wlID, err := db.GetWhitelistID(wlName)
	if err != nil {
		return err
	}
	ok, err := db.WhitelistEntryExists(value, wlID)
	if err != nil {
		return err
	}
	if !ok {
		return fmt.Errorf("Entry with value \"%s\" wasn't found in whitelist \"%s\"", value, wlName)
	}

	dbcommon.Log.Info("Changing entry \""+value+"\" in whitelist \""+wlName+"\" to \""+newValue+"\"...", nil)

	_, err = db.conn.Exec(
		"UPDATE whitelist_entry SET value = ? WHERE value = ? AND whitelist_id = ?",
		newValue, value, wlID,
	)
	if err != nil {
		return err
	}

	dbcommon.Log.Info("Changing entry \""+value+"\" in whitelist \""+wlName+"\" to \""+newValue+"\": OK", nil)

	db.policyGeneration.Add(1)
	return nil
}

func (db *Database) DeleteWhitelistEntry(value string, wlName string) error {
	wlID, err := db.GetWhitelistID(wlName)
	if err != nil {
		return err
	}
	ok, err := db.WhitelistEntryExists(value, wlID)
	if err != nil {
		return err
	}
	if !ok {
		return fmt.Errorf("Entry with value \"%s\" wasn't found in whitelist \"%s\"", value, wlName)
	}

	dbcommon.Log.Info("Deleting entry \""+value+"\" from whitelist \""+wlName+"\"...", nil)

	_, err = db.conn.Exec(
		"DELETE FROM whitelist_entry WHERE value = ? AND whitelist_id = ?",
		value, wlID,
	)
	if err != nil {
		return err
	}

	dbcommon.Log.Info("Deleting entry \""+value+"\" from whitelist \""+wlName+"\": OK", nil)

	db.policyGeneration.Add(1)
	return nil
}

func (db *Database) ReplaceWhitelistEntries(entries []string, name string) error {
	return db.SaveWhitelistEdit(name, name, entries, false)
}

// SaveWhitelistEdit creates or edits the list and publishes its timer only after commit.
func (db *Database) SaveWhitelistEdit(originalName, name string, entries []string, temporary bool) error {
	var duration int64
	if temporary {
		duration = 900
	}
	return db.saveWhitelistEdit(originalName, name, entries, duration, false)
}

func (db *Database) saveWhitelistEdit(originalName, name string, entries []string, duration int64, autoDelete bool) error {
	if strings.TrimSpace(name) == "" || (originalName != "" && duration != 0) {
		return errors.New("invalid whitelist edit")
	}
	db.timerMu.Lock()
	defer db.timerMu.Unlock()
	tx, err := db.conn.Begin()
	if err != nil {
		return err
	}
	defer tx.Rollback()

	var id string
	if originalName == "" {
		id = uuid.NewString()
		if _, err := tx.Exec("INSERT INTO whitelist (id, name) VALUES (?, ?)", id, name); err != nil {
			return err
		}
		if duration > 0 {
			if _, err := tx.Exec("INSERT INTO whitelist_timer (whitelist_id, duration_seconds, auto_delete) VALUES (?, ?, ?)", id, duration, autoDelete); err != nil {
				return err
			}
		}
	} else {
		if err := tx.QueryRow("SELECT id FROM whitelist WHERE name = ?", originalName).Scan(&id); err != nil {
			return err
		}
		if originalName != name {
			if _, err := tx.Exec("UPDATE whitelist SET name = ? WHERE id = ?", name, id); err != nil {
				return err
			}
		}
		if _, err := tx.Exec("DELETE FROM whitelist_entry WHERE whitelist_id = ?", id); err != nil {
			return err
		}
	}

	for position, value := range entries {
		if _, err := tx.Exec(
			"INSERT INTO whitelist_entry (id, value, whitelist_id, position) VALUES (?, ?, ?, ?)",
			uuid.New(), value, id, position,
		); err != nil {
			return err
		}
	}

	if err := tx.Commit(); err != nil {
		return err
	}
	if duration > 0 {
		d := time.Duration(duration) * time.Second
		db.timers[id] = &whitelistTimer{duration: d, remaining: d, updated: db.now(), autoDelete: autoDelete}
	}

	db.policyGeneration.Add(1)
	return nil
}

func (db *Database) SetWhitelistActive(name string, active bool) error {
	_, err := db.SetWhitelistsActive(map[string]bool{name: active})
	return err
}

func (db *Database) SetWhitelistsActive(states map[string]bool) (bool, error) {
	return db.changeWhitelistActivation(func(*sql.Tx) (map[string]bool, error) { return states, nil })
}

func (db *Database) changeWhitelistActivation(resolve func(*sql.Tx) (map[string]bool, error)) (bool, error) {
	db.timerMu.Lock()
	defer db.timerMu.Unlock()
	tx, err := db.conn.Begin()
	if err != nil {
		return false, err
	}
	defer tx.Rollback()
	states, err := resolve(tx)
	if err != nil {
		return false, err
	}
	changed := false
	timers := map[string]*whitelistTimer{}
	now := db.now()
	names := make([]string, 0, len(states))
	for name := range states {
		names = append(names, name)
	}
	slices.Sort(names)
	for _, name := range names {
		active := states[name]
		var id string
		var saved bool
		if err := tx.QueryRow("SELECT id, is_active FROM whitelist WHERE name = ?", name).Scan(&id, &saved); err != nil {
			return false, err
		}
		if timer, ok := db.timers[id]; ok {
			next := *timer
			next.remaining = timer.left(now)
			expired := timer.active && next.remaining <= 0
			if expired && timer.autoDelete {
				if err := deleteWhitelist(tx, id); err != nil {
					return false, err
				}
				timers[id] = nil
				changed = true
				continue
			}
			if timer.active == active && !expired {
				continue
			}
			if active && next.remaining <= 0 {
				next.remaining = next.duration
			}
			next.active = active
			next.updated = now
			timers[id] = &next
		} else {
			if saved == active {
				continue
			}
			if _, err := tx.Exec("UPDATE whitelist SET is_active = ? WHERE name = ?", active, name); err != nil {
				return false, err
			}
		}
		changed = true
	}
	if err := tx.Commit(); err != nil {
		return false, err
	}
	for id, timer := range timers {
		if timer == nil {
			delete(db.timers, id)
		} else {
			db.timers[id] = timer
		}
	}
	if changed {
		db.policyGeneration.Add(1)
	}
	return changed, nil
}
