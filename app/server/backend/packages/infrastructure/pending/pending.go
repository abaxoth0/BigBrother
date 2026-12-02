package pending

import (
	"bigbrother_server_backend/packages/domain/entity"
	"fmt"
	"sync"
	"time"

	"github.com/google/uuid"
)

const PendingUserTimeout = time.Minute * 10

// TODO add interface

type UserStorage struct {
	users   map[string]*entity.PendingUser
	claimed map[string]bool
	mu      sync.Mutex
}

func NewUserStorage() *UserStorage {
	return &UserStorage{
		users:   make(map[string]*entity.PendingUser),
		claimed: make(map[string]bool),
	}
}

func (s *UserStorage) invalidate() {
	now := time.Now()
	for name, pu := range s.users {
		if !s.claimed[name] && now.Sub(pu.CreatedAt) > PendingUserTimeout {
			delete(s.users, name)
		}
	}
}

func (s *UserStorage) GetAll() []*entity.PendingUser {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.invalidate()

	users := make([]*entity.PendingUser, 0, len(s.users))
	for _, u := range s.users {
		snapshot := *u
		users = append(users, &snapshot)
	}
	return users
}

func (s *UserStorage) Add(username, addr string, extra ...string) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.invalidate()

	if _, ok := s.users[username]; ok {
		return fmt.Errorf("user already pending")
	}

	signPublic := ""
	if len(extra) > 0 {
		signPublic = extra[0]
	}

	s.users[username] = &entity.PendingUser{
		RegistrationID: uuid.NewString(),
		Name:           username,
		Addr:           addr,
		SignPublic:     signPublic,
		CreatedAt:      time.Now(),
	}

	return nil
}

func (s *UserStorage) Pop(username string, registrationID ...string) (*entity.User, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	s.invalidate()

	user, ok := s.users[username]
	if !ok || !matchesRegistration(user, registrationID) {
		return nil, fmt.Errorf("no such pending user")
	}

	if s.claimed[username] {
		return nil, fmt.Errorf("approval in progress")
	}
	delete(s.users, username)
	return &entity.User{
		Name:       user.Name,
		Addr:       user.Addr,
		SignPublic: user.SignPublic,
	}, nil
}

func (s *UserStorage) Approve(username string, save func(entity.PendingUser) error, registrationID ...string) error {
	s.mu.Lock()
	s.invalidate()
	user := s.users[username]
	if user == nil || s.claimed[username] || !matchesRegistration(user, registrationID) {
		s.mu.Unlock()
		return fmt.Errorf("no available pending registration")
	}
	s.claimed[username] = true
	registration := *user
	s.mu.Unlock()

	err := save(registration)
	s.mu.Lock()
	defer s.mu.Unlock()
	delete(s.claimed, username)
	if err == nil {
		delete(s.users, username)
	}
	return err
}

func matchesRegistration(user *entity.PendingUser, ids []string) bool {
	return len(ids) == 0 || (len(ids) == 1 && user.RegistrationID == ids[0])
}
