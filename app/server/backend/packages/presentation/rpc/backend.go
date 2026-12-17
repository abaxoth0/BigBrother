//go:build windows

package rpc

import (
	buildlog "bigbrother_server_backend/packages/common/log"
	"context"
	"crypto/rsa"
	"crypto/subtle"
	"encoding/hex"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"net"
	"net/netip"
	"strings"
	"sync"
	"sync/atomic"
	"time"
	"unicode"
	"unicode/utf8"

	"bigbrother_server_backend/packages/application/processlist"
	"bigbrother_server_backend/packages/application/settings"
	"bigbrother_server_backend/packages/application/updates"
	whitelistapplication "bigbrother_server_backend/packages/application/whitelist"
	"bigbrother_server_backend/packages/domain/entity"
	"bigbrother_server_backend/packages/infrastructure/connection"
	"bigbrother_server_backend/packages/infrastructure/database"
	"bigbrother_server_backend/packages/infrastructure/notification"
	"bigbrother_server_backend/packages/infrastructure/pending"
)

type BackendHandler struct {
	releaseKey   func() (*rsa.PublicKey, error)
	db           database.DBInstance
	connManager  connection.Manager
	pendingUsers *pending.UserStorage
	bus          *notification.Manager
	updatePeers  sync.Map // username -> *updatePeer, for the lifetime of SUBSCRIBE
}

// Historic clients did not report an updater version. Only the 13-file client
// fetches process rules. Associate that observation with its live subscriber.
type updatePeer struct {
	session        context.Context
	host           string
	token          string
	processMonitor atomic.Bool
}

func (h *BackendHandler) updatePeer(conn net.Conn, credentials []string) *updatePeer {
	if len(credentials) == 2 {
		if value, ok := h.updatePeers.Load(credentials[0]); ok {
			peer := value.(*updatePeer)
			if peer.session.Err() == nil && peer.host == hostOf(conn.RemoteAddr()) &&
				subtle.ConstantTimeCompare([]byte(peer.token), []byte(credentials[1])) == 1 {
				return peer
			}
		}
	}
	return nil
}

func NewBackendHandler(
	db database.DBInstance,
	connManager connection.Manager,
	pendingUsers *pending.UserStorage,
	bus *notification.Manager,
) *BackendHandler {
	return &BackendHandler{
		releaseKey:   machineReleaseKey,
		db:           db,
		connManager:  connManager,
		pendingUsers: pendingUsers,
		bus:          bus,
	}
}

func (h *BackendHandler) handle(conn net.Conn) {
	defer func() {
		// Graceful close: send FIN before Close to avoid RST on Windows
		// (bufio.Scanner may buffer data, causing Close() to send RST)
		if tcp, ok := conn.(*net.TCPConn); ok {
			tcp.CloseWrite()
		}
		conn.Close()
	}()
	log.Info("Client connected", nil)

	scanner := newScanner(conn)
	for {
		conn.SetReadDeadline(time.Now().Add(requestReadTimeout))
		cmd, args, err := readRequest(scanner)
		if err != nil {
			if err != io.EOF {
				writeErrorTLV(conn, err.Error())
			}
			return
		}

		if buildlog.DiagnosticsEnabled {
			log.Debug("Received: "+cmd, nil)
		}

		switch cmd {
		case "GET_PROCESS_BLACKLIST", "GET_PROCESS_BLACKLIST_STATE":
			peer := h.updatePeer(conn, args)
			if len(args) != 2 || !h.authenticate(args[0], args[1]) {
				writeErrorTLV(conn, "invalid token")
				continue
			}
			if peer != nil {
				peer.processMonitor.Store(true)
			}
			raw, text, err := h.db.GetSettingPair(processlist.EnabledSetting, processlist.Setting)
			if err != nil {
				writeErrorTLV(conn, err.Error())
				continue
			}
			enabled, err := processlist.EnabledValue(raw)
			if err != nil {
				writeErrorTLV(conn, err.Error())
				continue
			}
			if cmd == "GET_PROCESS_BLACKLIST" && enabled == "0" {
				writeOK(conn)
				continue
			}
			entries, err := processlist.Compile(text)
			if err != nil {
				writeErrorTLV(conn, err.Error())
				continue
			}
			if cmd == "GET_PROCESS_BLACKLIST_STATE" {
				entries = append([]string{enabled}, entries...)
			}
			writeTLVResponse(conn, entries...)

		case "GET_CLIENT_UPDATE", "GET_CLIENT_UPDATE_DETAILS", "GET_CLIENT_UPDATE_V2", "GET_CLIENT_SETUP_UPDATE":
			if len(args) != 2 || !h.authenticate(args[0], args[1]) {
				writeErrorTLV(conn, "invalid token")
				continue
			}
			data, err := h.db.GetSetting("client_update")
			if err != nil {
				writeErrorTLV(conn, err.Error())
				continue
			}
			if data == "" {
				writeOK(conn)
				continue
			}
			publication, err := updates.ParsePublication(data)
			if err == nil {
				err = verifyPublication(publication, h.releaseKey)
			}
			if err != nil {
				writeErrorTLV(conn, err.Error())
				continue
			}
			peer := h.updatePeer(conn, args)
			manifest := publication.Select(cmd, peer != nil && peer.processMonitor.Load())
			if manifest == nil {
				writeOK(conn)
				continue
			}
			if cmd == "GET_CLIENT_UPDATE" {
				manifest.ReleaseNotes = nil
			}
			metadata, _ := json.Marshal(manifest)
			writeTLVResponse(conn, string(metadata))

		case "GET_WHITELIST":
			if len(args) < 2 {
				writeErrorTLV(conn, "Missing username or token")
				continue
			}
			if !h.authenticate(args[0], args[1]) {
				writeErrorTLV(conn, "invalid token")
				continue
			}
			wl, err := h.GetWhitelist(args[0])
			if err != nil {
				writeErrorTLV(conn, err.Error())
				continue
			}
			var data []string
			for _, entry := range wl {
				data = append(data, entry.Value)
			}
			writeTLVResponse(conn, data...)

		case "REGISTER":
			peer := hostOf(conn.RemoteAddr())
			if !h.pendingUsers.AllowRequest(peer) {
				writeErrorTLV(conn, "registration rate limit reached")
				return
			}
			if len(args) < 1 {
				writeErrorTLV(conn, "Missing name")
				continue
			}
			addr := ""
			if len(args) >= 2 && args[1] != "" {
				ip, err := netip.ParseAddr(args[1])
				if err != nil || strings.ContainsFunc(ip.Zone(), func(r rune) bool { return r < '0' || r > '9' }) {
					writeErrorTLV(conn, "invalid reported IP address")
					continue
				}
				addr = ip.Unmap().String()
			}
			if !utf8.ValidString(args[0]) || strings.TrimSpace(args[0]) == "" || strings.ContainsFunc(args[0], func(r rune) bool {
				return unicode.IsControl(r) || unicode.In(r, unicode.Cf, unicode.Zl, unicode.Zp)
			}) {
				writeErrorTLV(conn, "invalid registration name")
				continue
			}
			signPublic := ""
			if len(args) >= 3 {
				signPublic = args[2]
			}
			if signPublic != "" {
				if _, ok := parseP256Public(signPublic); !ok {
					writeErrorTLV(conn, "invalid registration public key")
					continue
				}
			}
			if err := h.pendingUsers.Add(args[0], addr, peer, signPublic); err != nil {
				writeErrorTLV(conn, err.Error())
			} else {
				h.bus.Publish(notification.Event{
					Type: notification.PendingAdded,
					Data: map[string]string{"name": args[0], "addr": peer},
				})
				writeOK(conn)
			}

		case "CONNECT":
			if len(args) < 3 {
				writeErrorTLV(conn, "Missing name, address or token")
				continue
			}
			if !h.authenticate(args[0], args[2]) {
				writeErrorTLV(conn, "invalid token")
				continue
			}
			addr := args[1]
			if addr == "" {
				addr = conn.RemoteAddr().String()
			}
			if err := h.ConnectUser(args[0], addr); err != nil {
				writeErrorTLV(conn, err.Error())
			} else {
				h.bus.Publish(notification.Event{
					Type: notification.UserConnected,
					Data: map[string]string{"name": args[0], "addr": addr},
				})
				writeOK(conn)
			}

		case "DISCONNECT":
			if len(args) < 2 {
				writeErrorTLV(conn, "Missing name or token")
				continue
			}
			if !h.authenticate(args[0], args[1]) {
				writeErrorTLV(conn, "invalid token")
				continue
			}
			if err := h.connManager.DeleteConnection(args[0]); err != nil {
				writeErrorTLV(conn, err.Error())
			} else {
				writeOK(conn)
			}

		case "REFRESH":
			if len(args) < 2 {
				writeErrorTLV(conn, "Missing name or token")
				continue
			}
			if !h.authenticate(args[0], args[1]) {
				writeErrorTLV(conn, "invalid token")
				continue
			}
			if err := h.RefreshConnection(args[0]); err != nil {
				writeErrorTLV(conn, err.Error())
			} else {
				writeOK(conn)
			}

		case "GET_STATUS":
			writeOK(conn)

		case "GET_SERVER_NAME":
			name, err := h.db.GetSetting("server_name")
			if err != nil || name == "" {
				name = settingsapplication.DefaultServerName
			}
			writeTLVResponse(conn, name)

		case "PING":
			writeOK(conn)

		case "GET_FILTRATION":
			filt, _ := h.db.GetSetting("filtration_enabled")
			if filt == "" {
				filt = "1"
			}
			writeTLVResponse(conn, filt)

		case "GET_TOKEN_CHALLENGE":
			if len(args) < 1 {
				writeErrorTLV(conn, "Missing name")
				continue
			}
			if _, err := h.db.GetUserByName(args[0]); err != nil {
				writeErrorTLV(conn, "user not found")
				continue
			}
			nonce, err := newChallenge(args[0])
			if err != nil {
				writeErrorTLV(conn, "failed to issue challenge")
				continue
			}
			writeTLVResponse(conn, nonce)

		case "GET_TOKEN":
			if len(args) < 3 {
				writeErrorTLV(conn, "Missing name, challenge or signature")
				continue
			}
			if !consumeChallenge(args[0], args[1]) {
				writeErrorTLV(conn, "invalid or expired challenge")
				continue
			}
			u, err := h.db.GetUserByName(args[0])
			if err != nil {
				writeErrorTLV(conn, "user not found")
				continue
			}
			if u.SignPublic == "" {
				writeErrorTLV(conn, "client key not registered")
				continue
			}
			if !verifyClientSignature(u.SignPublic, args[0], args[1], args[2]) {
				writeErrorTLV(conn, "signature verify failed")
				continue
			}
			if u.Token == "" {
				writeTLVResponse(conn, "NOT_SET")
				continue
			}
			writeTLVResponse(conn, u.Token)

		case "SUBSCRIBE":
			if len(args) < 2 {
				writeErrorTLV(conn, "Missing name or token")
				continue
			}
			name := args[0]
			if !h.authenticate(name, args[1]) {
				writeErrorTLV(conn, "invalid token")
				continue
			}
			session, err := h.connManager.GetConnection(name)
			if err == nil && session.GetUser().Token != args[1] {
				h.connManager.DeleteSession(name, session.ID())
				err = connection.ErrConnectionNotFound
			}
			createdSession := false
			if err != nil {
				user, userErr := h.db.GetUserByName(name)
				if userErr != nil {
					writeErrorTLV(conn, userErr.Error())
					continue
				}
				session, err = h.connManager.NewConnection(user)
				if err == nil {
					createdSession = true
					h.bus.Publish(notification.Event{Type: notification.UserConnected,
						Data: map[string]string{"name": name, "addr": user.Addr}})
				}
				if errors.Is(err, connection.ErrAlreadyConnected) {
					session, err = h.connManager.GetConnection(name)
				}
				if err != nil {
					writeErrorTLV(conn, err.Error())
					continue
				}
			}
			sub := notification.NewClientSubscriber(conn, 4096, name)
			peer := &updatePeer{session: session.Context(), host: hostOf(conn.RemoteAddr()), token: args[1]}
			if err := h.bus.Subscribe(sub, func() error {
				h.updatePeers.Store(name, peer)
				return writeOK(conn)
			}); err != nil {
				if createdSession {
					h.connManager.DeleteSession(name, session.ID())
				}
				if err != notification.ErrSubscriberLimit {
					h.updatePeers.CompareAndDelete(name, peer)
					return
				}
				writeErrorTLV(conn, err.Error())
				continue
			}
			defer h.updatePeers.CompareAndDelete(name, peer)
			conn.SetReadDeadline(time.Time{}) // pushed events/heartbeats, no request deadline
			watchDone := make(chan struct{})
			go func() {
				select {
				case <-session.Context().Done():
					var terminal *notification.Event
					if errors.Is(context.Cause(session.Context()), connection.ErrDisconnectedByServer) {
						terminal = &notification.Event{Type: notification.ClientDisconnected, Data: map[string]string{"name": name}}
					}
					h.bus.RemoveWithEvent(sub, terminal)
				case <-watchDone:
				}
			}()
			scanner := newScanner(conn)
			for scanner.Scan() {
				line := scanner.Text()
				if line == "" {
					continue
				}
				if session.Context().Err() != nil {
					continue
				}
				// Revalidate on heartbeat so rotated tokens cannot retain a subscription.
				if !h.authenticate(name, args[1]) {
					break
				}
				if strings.HasPrefix(line, "POLICY ") {
					var report struct {
						WhitelistRevision *string `json:"whitelistRevision"`
						FiltrationEnabled *bool   `json:"filtrationEnabled"`
						BlockIpv6         *bool   `json:"blockIpv6"`
						CanSetIpv6Block   bool    `json:"canSetIpv6Block"`
					}
					if err := json.Unmarshal([]byte(strings.TrimPrefix(line, "POLICY ")), &report); err != nil ||
						report.WhitelistRevision == nil || report.FiltrationEnabled == nil || report.BlockIpv6 == nil {
						continue
					}
					policy := connection.PolicyStatus{WhitelistRevision: *report.WhitelistRevision,
						FiltrationEnabled: *report.FiltrationEnabled, BlockIpv6: *report.BlockIpv6, CanSetIpv6Block: report.CanSetIpv6Block}
					if policy.WhitelistRevision != "" {
						if digest, err := hex.DecodeString(policy.WhitelistRevision); err != nil || len(digest) != 32 {
							continue
						}
					}
					if changed, err := h.connManager.RefreshSession(name, session.ID(), &policy); err == nil && changed {
						h.bus.Publish(notification.Event{Type: notification.ClientPolicyChanged,
							Data: map[string]string{"name": name}})
					}
					continue
				}
				h.connManager.RefreshSession(name, session.ID(), nil)
			}
			close(watchDone)
			h.bus.Remove(sub)
			h.connManager.DeleteSession(name, session.ID())
			return

		default:
			writeErrorTLV(conn, fmt.Sprintf("unknown command: %s", cmd))
		}
	}
}

func (s *BackendHandler) GetWhitelist(username string) ([]*entity.WhitelistEntry, error) {
	if _, err := s.db.GetUserByName(username); err != nil {
		return nil, err
	}
	composition, err := whitelistapplication.Compose(s.db)
	if err != nil {
		return nil, err
	}
	return composition.Entries, nil
}

func (s *BackendHandler) ConnectUser(name string, addr string) error {
	user, err := s.db.GetUserByName(name)
	if err != nil {
		return errors.New("user not found")
	}

	if _, err := s.connManager.GetConnection(name); err == nil {
		return errors.New("user already connected")
	}

	if err := s.db.ChangeUserAddr(name, addr); err != nil {
		return err
	}
	user.Addr = addr
	_, err = s.connManager.NewConnection(user)
	return err
}

func (s *BackendHandler) RefreshConnection(name string) error {
	return s.connManager.RefreshConnection(name)
}

// authenticate verifies a client-supplied per-user token (constant-time). Users
// that predate token issuance (empty token) are rejected until re-approved.
func (s *BackendHandler) authenticate(username, token string) bool {
	u, err := s.db.GetUserByName(username)
	if err != nil || u.Token == "" {
		return false
	}
	return subtle.ConstantTimeCompare([]byte(u.Token), []byte(token)) == 1
}
