package sqlite

import (
	"bigbrother_server_backend/packages/common/log"
	"bigbrother_server_backend/packages/domain/entity"
	dbcommon "bigbrother_server_backend/packages/infrastructure/database/common"
	"database/sql"
	"errors"
	"fmt"
	"slices"

	"github.com/abaxoth0/Ain/errs"
	"github.com/google/uuid"
	"github.com/ncruces/go-sqlite3"
)

func (db *Database) GetUsers() ([]*entity.User, error) {
	rows, err := db.conn.Query("SELECT name, addr FROM user ORDER BY name")
	if err != nil {
		return nil, err
	}
	defer rows.Close()
	users := []*entity.User{}
	for rows.Next() {
		user := &entity.User{}
		if err := rows.Scan(&user.Name, &user.Addr); err != nil {
			return nil, err
		}
		users = append(users, user)
	}
	return users, rows.Err()
}

func (db *Database) GetUserByName(username string) (*entity.User, error) {
	if log.DiagnosticsEnabled {
		dbcommon.Log.Trace("Getting user with name \""+username+"\"...", nil)
	}

	row := db.conn.QueryRow(
		"SELECT id, name, addr, whitelist_id, token, sign_public FROM user WHERE name = ?",
		username,
	)

	user := entity.User{}
	var id []byte
	var wlID sql.NullString
	var token sql.NullString
	var signPublic sql.NullString
	if err := row.Scan(&id, &user.Name, &user.Addr, &wlID, &token, &signPublic); err != nil {
		return nil, err
	}
	user.Id = string(id)
	user.WhitelistID = wlID.String
	user.Token = token.String
	user.SignPublic = signPublic.String

	if log.DiagnosticsEnabled {
		dbcommon.Log.Trace("Getting user with name \""+username+"\": OK", nil)
	}

	return &user, nil
}

// FIXME Code duplication
func (db *Database) GetUserByAddr(userAddr string) (*entity.User, error) {
	if log.DiagnosticsEnabled {
		dbcommon.Log.Trace("Getting user with address \""+userAddr+"\"...", nil)
	}

	row := db.conn.QueryRow(
		"SELECT id, name, addr, whitelist_id, token, sign_public FROM user WHERE addr = ?",
		userAddr,
	)

	user := entity.User{}
	var id []byte
	var wlID sql.NullString
	var token sql.NullString
	var signPublic sql.NullString
	if err := row.Scan(&id, &user.Name, &user.Addr, &wlID, &token, &signPublic); err != nil {
		return nil, err
	}
	user.Id = string(id)
	user.WhitelistID = wlID.String
	user.Token = token.String
	user.SignPublic = signPublic.String

	if log.DiagnosticsEnabled {
		dbcommon.Log.Trace("Getting user with address \""+userAddr+"\": OK", nil)
	}

	return &user, nil
}

// SetUserToken stores (or clears) the auth token for a user.
func (db *Database) SetUserToken(username string, token string) error {
	return checkUserUpdate(db.conn.Exec("UPDATE user SET token = ? WHERE name = ?", token, username))
}

// SetUserSignPublic stores the client's P-256 public key (hex).
func (db *Database) SetUserSignPublic(username string, signPublic string) error {
	return checkUserUpdate(db.conn.Exec("UPDATE user SET sign_public = ? WHERE name = ?", signPublic, username))
}

func (db *Database) CreateUser(name, addr string) (string, error) {
	var id string
	err := db.conn.QueryRow("INSERT INTO user(id, name, addr) VALUES (?, ?, ?) RETURNING id",
		uuid.NewString(), name, addr).Scan(&id)
	return id, err
}

func (db *Database) EnrollUser(user entity.PendingUser, token string) error {
	if token == "" {
		return errors.New("empty enrollment token")
	}
	_, err := db.conn.Exec("INSERT INTO user(id, name, addr, token, sign_public) VALUES (?, ?, ?, ?, ?)",
		uuid.NewString(), user.Name, user.EnrollmentAddress(), token, user.SignPublic)
	if errors.Is(err, sqlite3.CONSTRAINT_UNIQUE) {
		return errors.New("name or address is already registered")
	}
	return err
}

func (db *Database) ReplaceEnrollment(user entity.PendingUser, token string, previous entity.User) error {
	if token == "" || user.SignPublic == "" || previous.Name != user.Name {
		return errors.New("replacement requires the registered name and a new identity key")
	}
	return checkUserUpdate(db.conn.Exec(`UPDATE user SET addr = ?, token = ?, sign_public = ?
        WHERE id = ? AND name = ? AND addr = ? AND COALESCE(token, '') = ? AND COALESCE(sign_public, '') = ?`,
		user.EnrollmentAddress(), token, user.SignPublic, previous.Id, previous.Name, previous.Addr, previous.Token, previous.SignPublic))
}

func checkUserUpdate(result sql.Result, err error) error {
	if err != nil {
		return err
	}
	count, err := result.RowsAffected()
	if err == nil && count != 1 {
		return sql.ErrNoRows
	}
	return err
}

func (db *Database) changeUserProperty(property, username string, newValue any, tx *sql.Tx) error {
	if !slices.Contains([]string{"name", "addr", "whitelist_id"}, property) {
		return errors.New("invalid user property: " + property)
	}
	var writer dbcommon.Executor = db.conn
	if tx != nil {
		writer = tx
	}
	result, err := writer.Exec("UPDATE user SET "+property+" = ? WHERE name = ?", newValue, username)
	if errors.Is(err, sqlite3.CONSTRAINT_UNIQUE) {
		return errs.NewStatusError(fmt.Sprintf("Unique constraint violation for attribute %s with value %v", property, newValue), errs.StatusConflict.Status())
	}
	return checkUserUpdate(result, err)
}

func (db *Database) ChangeUserAddr(username string, newAddr string) error {
	return db.changeUserProperty("addr", username, newAddr, nil)
}

func (db *Database) ChangeUserName(username string, newUsername string) error {
	return db.changeUserProperty("name", username, newUsername, nil)
}

func (db *Database) ChangeUsersWhitelist(newWhitelistName string, usernames ...string) error {
	tx, err := db.conn.Begin()
	if err != nil {
		return err
	}
	defer tx.Rollback()
	var whitelistID string
	if err := tx.QueryRow("SELECT id FROM whitelist WHERE name = ?", newWhitelistName).Scan(&whitelistID); err != nil {
		return err
	}
	for _, username := range usernames {
		if err := db.changeUserProperty("whitelist_id", username, whitelistID, tx); err != nil {
			return err
		}
	}
	return tx.Commit()
}

func (db *Database) DeleteUsers(usernames ...string) error {
	transaction, err := dbcommon.NewTransaction(
		"user(-s) delete",
		db.conn,
		func(tx *sql.Tx, username string) error {
			dbcommon.Log.Info("Deleting user \""+username+"\"...", nil)
			if _, err := tx.Exec("DELETE FROM user WHERE name = ?", username); err != nil {
				return err
			}
			dbcommon.Log.Info("Deleting user \""+username+"\": OK", nil)
			return nil
		},
		usernames...,
	)
	if err != nil {
		return err
	}
	return transaction.Commit()
}
