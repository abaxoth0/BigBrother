package entity

import "time"

type User struct {
	Id          string
	Name        string
	Addr        string
	WhitelistID string
	Token       string
	SignPublic  string // Uncompressed P-256 public point, hex encoded
}

type PendingUser struct {
	RegistrationID string
	Name           string
	Addr           string
	CreatedAt      time.Time
	SignPublic     string
	ObservedAddr   string
}

func (user PendingUser) EnrollmentAddress() string {
	if user.Addr != "" {
		return user.Addr
	}
	return user.ObservedAddr
}
