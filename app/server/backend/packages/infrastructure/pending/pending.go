package pending

import (
	"bigbrother_server_backend/packages/domain/entity"
	"fmt"
	"sync"
	"time"

	"github.com/google/uuid"
)

const PendingUserTimeout = time.Minute * 10
const maxPending = 128
const maxPendingPerPeer = 8
const requestsPerMinute = 128
const peerRequestsPerMinute = 12

// TODO add interface

type UserStorage struct {
	users        map[string]*entity.PendingUser
	claimed      map[string]bool
	mu           sync.Mutex
	periodEnd    time.Time
	requests     int
	peerRequests map[string]int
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

func (s *UserStorage) AllowRequest(peer string) bool {
	s.mu.Lock()
	defer s.mu.Unlock()
	now := time.Now()
	if !now.Before(s.periodEnd) {
		s.periodEnd = now.Add(time.Minute)
		s.requests = 0
		s.peerRequests = make(map[string]int)
	}
	if s.requests >= requestsPerMinute || s.peerRequests[peer] >= peerRequestsPerMinute {
		return false
	}
	s.requests++
	s.peerRequests[peer]++
	return true
}

func (s *UserStorage) Add(username, addr, observedAddr, signPublic string) error {
	if username == "" || len(username) > 128 || len(addr) > 128 || len(observedAddr) > 128 || len(signPublic) > 130 {
		return fmt.Errorf("invalid registration fields")
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	s.invalidate()
	if len(s.users) >= maxPending {
		return fmt.Errorf("registration queue full")
	}
	if _, ok := s.users[username]; ok {
		return fmt.Errorf("user already pending")
	}
	count := 0
	for _, request := range s.users {
		if request.ObservedAddr == observedAddr {
			count++
		}
	}
	if count >= maxPendingPerPeer {
		return fmt.Errorf("too many pending registrations from this peer")
	}

	s.users[username] = &entity.PendingUser{
		RegistrationID: uuid.NewString(),
		Name:           username,
		Addr:           addr,
		SignPublic:     signPublic,
		ObservedAddr:   observedAddr,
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
		Addr:       user.EnrollmentAddress(),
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
