package userapplication

import "bigbrother_server_backend/packages/domain/entity"

type QueryHandler interface {
	GetUsers() ([]*entity.User, error)
	GetUserByName(username string) (*entity.User, error)
	GetUserByAddr(userAddr string) (*entity.User, error)
}

type CommandHandler interface {
	EnrollUser(user entity.PendingUser, token string) error
	ReplaceEnrollment(user entity.PendingUser, token string, previous entity.User) error
	CreateUser(name, addr string) (string, error)
	ChangeUserAddr(username string, newAddr string) error
	ChangeUserName(username string, newUsername string) error
	ChangeUsersWhitelist(newWhitelistName string, usernames ...string) error
	DeleteUsers(usernames ...string) error
	SetUserToken(username string, token string) error
	SetUserSignPublic(username string, signPublic string) error
}

type UseCases interface {
	QueryHandler
	CommandHandler
}
