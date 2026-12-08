package pending

import (
	"bigbrother_server_backend/packages/domain/entity"
	"errors"
	"fmt"
	"testing"
	"time"
)

func TestPendingAddPop(t *testing.T) {
	s := NewUserStorage()

	if err := s.Add("alice", "1.2.3.4", "1.2.3.4", ""); err != nil {
		t.Fatalf("Add: %v", err)
	}
	if err := s.Add("alice", "1.2.3.4", "1.2.3.4", ""); err == nil {
		t.Fatal("expected duplicate add to fail")
	}
	if err := s.Add("bob", "5.6.7.8", "5.6.7.8", ""); err != nil {
		t.Fatalf("Add bob: %v", err)
	}

	got := s.GetAll()
	if len(got) != 2 {
		t.Fatalf("expected 2 pending, got %d", len(got))
	}

	user, err := s.Pop("alice")
	if err != nil {
		t.Fatalf("Pop: %v", err)
	}
	if user.Name != "alice" || user.Addr != "1.2.3.4" {
		t.Fatalf("unexpected user: %+v", user)
	}
	if _, err := s.Pop("alice"); err == nil {
		t.Fatal("expected second pop to fail")
	}
}

func TestPendingExpiry(t *testing.T) {
	s := NewUserStorage()

	if err := s.Add("old", "1.1.1.1", "1.1.1.1", ""); err != nil {
		t.Fatalf("Add: %v", err)
	}

	s.mu.Lock()
	s.users["old"].CreatedAt = time.Now().Add(-PendingUserTimeout - time.Second)
	s.mu.Unlock()

	if got := s.GetAll(); len(got) != 0 {
		t.Fatalf("expected expired pending to be dropped, got %d", len(got))
	}
}

func TestApprovalFailureRetainsExactRequest(t *testing.T) {
	s := NewUserStorage()
	if err := s.Add("alice", "addr", "peer", "original-key"); err != nil {
		t.Fatal(err)
	}
	writing := make(chan struct{})
	release := make(chan struct{})
	result := make(chan error, 1)
	go func() {
		result <- s.Approve("alice", func(entity.PendingUser) error {
			close(writing)
			<-release
			return errors.New("save failed")
		})
	}()
	<-writing
	if err := s.Approve("alice", func(entity.PendingUser) error { return nil }); err == nil {
		t.Fatal("double approval")
	}
	if _, err := s.Pop("alice"); err == nil {
		t.Fatal("rejected during approval")
	}
	if err := s.Add("alice", "other", "peer", "other-key"); err == nil {
		t.Fatal("replaced during approval")
	}
	close(release)
	if <-result == nil {
		t.Fatal("save error lost")
	}
	if err := s.Approve("alice", func(u entity.PendingUser) error {
		if u.SignPublic != "original-key" || u.Addr != "addr" {
			t.Fatalf("wrong pending user: %+v", u)
		}
		return nil
	}); err != nil {
		t.Fatal(err)
	}
	if got := s.GetAll(); len(got) != 0 {
		t.Fatalf("committed claim retained: %v", got)
	}
	if err := s.Add("alice", "other", "peer", "other-key"); err != nil {
		t.Fatal(err)
	}
}

func TestEnrollmentBudgets(t *testing.T) {
	store := NewUserStorage()
	for i := range peerRequestsPerMinute {
		if !store.AllowRequest("peer") {
			t.Fatalf("request %d rejected", i)
		}
	}
	if store.AllowRequest("peer") {
		t.Fatal("peer exceeded request quota")
	}
	for i := peerRequestsPerMinute; i < requestsPerMinute; i++ {
		if !store.AllowRequest(fmt.Sprint(i)) {
			t.Fatal("independent peer denied early")
		}
	}
	if store.AllowRequest("next") {
		t.Fatal("global request quota exceeded")
	}
	store.periodEnd = time.Now().Add(-time.Second)
	if !store.AllowRequest("peer") {
		t.Fatal("quota failed to reset")
	}

	for i := range maxPendingPerPeer {
		if err := store.Add(fmt.Sprint(i), "claimed", "peer", ""); err != nil {
			t.Fatal(err)
		}
	}
	if err := store.Add("extra", "another claimed address", "peer", ""); err == nil {
		t.Fatal("peer exceeded queue quota")
	}
	for i := maxPendingPerPeer; i < maxPending; i++ {
		if err := store.Add(fmt.Sprint(i), "reported", fmt.Sprint(i), ""); err != nil {
			t.Fatal(err)
		}
	}
	if err := store.Add("extra", "addr", "new-peer", ""); err == nil {
		t.Fatal("global queue quota exceeded")
	}
}
