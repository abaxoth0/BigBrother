package sqlite

import (
	"encoding/json"
	"time"

	whitelist "bigbrother_server_backend/packages/application/whitelist"
	"bigbrother_server_backend/packages/domain/entity"
)

type policyRevision struct {
	generation uint64
	value      string
	expires    time.Time
}

func (db *Database) GetWhitelistSnapshot(activeOnly bool) (*entity.WhitelistSnapshot, error) {
	db.timerMu.Lock()
	defer db.timerMu.Unlock()
	return db.readWhitelistSnapshot(db.now(), activeOnly)
}

// Called with timerMu held to keep the runtime timers consistent with the SQL snapshot.
func (db *Database) readWhitelistSnapshot(now time.Time, activeOnly bool) (*entity.WhitelistSnapshot, error) {
	tx, err := db.conn.Begin()
	if err != nil {
		return nil, err
	}
	defer tx.Rollback()
	lists, err := db.readWhitelistRows(tx.Query, now)
	if err != nil {
		return nil, err
	}
	snapshot := &entity.WhitelistSnapshot{Lists: lists, EntriesByList: map[string][]*entity.WhitelistEntry{}}
	query := "SELECT id, value, whitelist_id FROM whitelist_entry"
	var args []any
	if activeOnly {
		selected := make(map[string]bool)
		for _, list := range lists {
			if list.IsActive {
				selected[list.ID] = true
				if list.ParentID != "" {
					selected[list.ParentID] = true
				}
			}
		}
		if len(selected) == 0 {
			return snapshot, tx.Commit()
		}
		if len(selected) < len(lists) {
			ids := make([]string, 0, len(selected))
			for id := range selected {
				ids = append(ids, id)
			}
			encoded, err := json.Marshal(ids)
			if err != nil {
				return nil, err
			}
			query += " WHERE whitelist_id IN (SELECT value FROM json_each(?))"
			args = append(args, string(encoded))
		}
	}
	rows, err := tx.Query(query+" ORDER BY whitelist_id, position, rowid", args...)
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	for rows.Next() {
		entry := new(entity.WhitelistEntry)
		if err := rows.Scan(&entry.ID, &entry.Value, &entry.WhitelistID); err != nil {
			return nil, err
		}
		snapshot.EntriesByList[entry.WhitelistID] = append(snapshot.EntriesByList[entry.WhitelistID], entry)
	}
	if err := rows.Err(); err != nil {
		return nil, err
	}
	return snapshot, tx.Commit()
}

func (db *Database) GetWhitelistRevision() (string, error) {
	db.timerMu.Lock()
	defer db.timerMu.Unlock()
	now := db.now()
	generation := db.policyGeneration.Load()
	cached := db.policyRevision
	if cached.generation == generation && cached.value != "" && (cached.expires.IsZero() || now.Before(cached.expires)) {
		return cached.value, nil
	}
	snapshot, err := db.readWhitelistSnapshot(now, true)
	if err != nil {
		return "", err
	}
	composition, err := whitelist.ComposeSnapshot(snapshot)
	if err != nil {
		return "", err
	}
	next := policyRevision{generation: generation, value: whitelist.Revision(composition.Entries)}
	for _, timer := range db.timers {
		until := timer.updated.Add(timer.remaining)
		if timer.active && now.Before(until) && (next.expires.IsZero() || until.Before(next.expires)) {
			next.expires = until
		}
	}
	db.policyRevision = next
	return next.value, nil
}
