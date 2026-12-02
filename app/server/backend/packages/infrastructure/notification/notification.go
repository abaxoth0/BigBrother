package notification

import (
	"bufio"
	"errors"
	"fmt"
	"net"
	"strconv"
	"sync"
	"time"
)

type EventType int

const (
	UserConnected EventType = iota
	UserDisconnected
	PendingAdded
	PendingRemoved
	UserApproved
	UserRejected
	WhitelistChanged
	FiltrationToggled
	ClientUpdateChanged
	ClientIpv6BlockChanged
	ClientPolicyChanged
	ClientDisconnected
	WhitelistSyncRequested
	ProcessBlacklistChanged
)

func (e EventType) String() string {
	switch e {
	case UserConnected:
		return "USER_CONNECTED"
	case UserDisconnected:
		return "USER_DISCONNECTED"
	case PendingAdded:
		return "PENDING_ADDED"
	case PendingRemoved:
		return "PENDING_REMOVED"
	case UserApproved:
		return "USER_APPROVED"
	case UserRejected:
		return "USER_REJECTED"
	case WhitelistChanged:
		return "WHITELIST_CHANGED"
	case ClientUpdateChanged:
		return "CLIENT_UPDATE_CHANGED"
	case ClientIpv6BlockChanged:
		return "CLIENT_IPV6_BLOCK_CHANGED"
	case ClientPolicyChanged:
		return "CLIENT_POLICY_CHANGED"
	case ClientDisconnected:
		return "CLIENT_DISCONNECTED"
	case ProcessBlacklistChanged:
		return "PROCESS_BLACKLIST_CHANGED"
	case WhitelistSyncRequested:
		return "WHITELIST_SYNC_REQUESTED"
	case FiltrationToggled:
		return "FILTRATION_TOGGLED"
	default:
		return "UNKNOWN"
	}
}

type Event struct {
	Type EventType
	Data map[string]string
}

type Subscriber struct {
	client    string
	remote    bool
	Conn      net.Conn
	Writer    *bufio.Writer
	EventCh   chan Event
	done      chan struct{}
	closeOnce sync.Once
	terminal  *Event
}

func (s *Subscriber) Close() {
	s.closeWithEvent(nil)
}

func (s *Subscriber) closeWithEvent(event *Event) {
	s.closeOnce.Do(func() {
		s.terminal = event
		if event != nil {
			s.Conn.SetWriteDeadline(time.Now().Add(time.Second))
		}
		close(s.done)
		if event == nil {
			s.Conn.Close()
		}
	})
}

func (s *Subscriber) IsClosed() bool {
	select {
	case <-s.done:
		return true
	default:
		return false
	}
}

func NewSubscriber(conn net.Conn, bufSize int) *Subscriber {
	return &Subscriber{
		Conn:    conn,
		Writer:  bufio.NewWriterSize(conn, bufSize),
		EventCh: make(chan Event, 64),
		done:    make(chan struct{}),
	}
}

func NewClientSubscriber(conn net.Conn, bufSize int, name string) *Subscriber {
	sub := NewSubscriber(conn, bufSize)
	sub.remote, sub.client = true, name
	return sub
}

func (s *Subscriber) accepts(event Event) bool {
	if !s.remote {
		return true
	}
	switch event.Type {
	case WhitelistChanged, WhitelistSyncRequested, FiltrationToggled, ProcessBlacklistChanged, ClientUpdateChanged:
		return true
	case ClientIpv6BlockChanged, UserApproved:
		return s.client != "" && event.Data["name"] == s.client
	default:
		return false
	}
}

type Manager struct {
	notify      func(Event)
	mu          sync.RWMutex
	subscribers map[*Subscriber]struct{}
}

func NewManager() *Manager {
	return NewManagerWithNotifier(nil)
}

func NewManagerWithNotifier(notify func(Event)) *Manager {
	return &Manager{
		notify:      notify,
		subscribers: make(map[*Subscriber]struct{}),
	}
}

// MaxSubscribers caps how many push subscribers the manager holds (a LAN peer
// shouldn't be able to open unbounded subscriptions and exhaust memory/events).
const MaxSubscribers = 128

var ErrSubscriberLimit = errors.New("subscriber limit reached")

func (m *Manager) Subscribe(sub *Subscriber, acknowledge func() error) error {
	m.mu.Lock()
	if len(m.subscribers) >= MaxSubscribers {
		m.mu.Unlock()
		return ErrSubscriberLimit
	}
	m.subscribers[sub] = struct{}{}
	m.mu.Unlock()
	if acknowledge != nil {
		if err := acknowledge(); err != nil {
			m.Remove(sub)
			return err
		}
	}
	go m.writeLoop(sub)
	return nil
}

func (m *Manager) Remove(sub *Subscriber) {
	m.RemoveWithEvent(sub, nil)
}

func (m *Manager) RemoveWithEvent(sub *Subscriber, event *Event) {
	m.mu.Lock()
	_, exists := m.subscribers[sub]
	if exists {
		delete(m.subscribers, sub)
	}
	m.mu.Unlock()
	if exists {
		sub.closeWithEvent(event)
	}
}

func (m *Manager) Publish(event Event) {
	if m.notify != nil {
		m.notify(event)
	}
	var overflow []*Subscriber
	m.mu.RLock()
	for sub := range m.subscribers {
		if !sub.accepts(event) {
			continue
		}
		select {
		case sub.EventCh <- event:
		default:
			overflow = append(overflow, sub)
		}
	}
	m.mu.RUnlock()
	for _, sub := range overflow {
		m.Remove(sub)
	}
}

func (m *Manager) writeEvent(sub *Subscriber, event Event) error {
	if err := sub.Conn.SetWriteDeadline(time.Now().Add(time.Second)); err != nil {
		return err
	}
	writer := sub.Writer
	if _, err := fmt.Fprint(writer, "EVENT\n"); err != nil {
		writer.Flush()
		return err
	}
	if err := writeTLV(writer, event.Type.String()); err != nil {
		writer.Flush()
		return err
	}
	for k, v := range event.Data {
		if err := writeTLV(writer, k+"="+v); err != nil {
			writer.Flush()
			return err
		}
	}
	if _, err := fmt.Fprint(writer, "\n"); err != nil {
		writer.Flush()
		return err
	}
	return writer.Flush()
}

func writeTLV(writer *bufio.Writer, value string) error {
	if _, err := fmt.Fprint(writer, strconv.Itoa(len(value))+"\n"); err != nil {
		return err
	}
	if _, err := fmt.Fprint(writer, value+"\n"); err != nil {
		return err
	}
	return nil
}

func (m *Manager) writeLoop(sub *Subscriber) {
	defer sub.Conn.Close()
	defer func() {
		m.Remove(sub)
	}()
	for {
		select {
		case <-sub.done:
			if sub.terminal != nil {
				m.writeEvent(sub, *sub.terminal)
			}
			return
		default:
		}
		select {
		case event := <-sub.EventCh:
			if sub.IsClosed() {
				if sub.terminal != nil {
					m.writeEvent(sub, *sub.terminal)
				}
				return
			}
			if err := m.writeEvent(sub, event); err != nil {
				// Stalled or broken subscriber: close its conn so the handler's
				// read loop unblocks too, then exit; the deferred Remove cleans up.
				sub.Conn.Close()
				return
			}
		case <-sub.done:
			if sub.terminal != nil {
				m.writeEvent(sub, *sub.terminal)
			}
			return
		}
	}
}
