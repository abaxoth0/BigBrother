//go:build windows

//go:generate make -C .. resources

package main

import (
	"bigbrother_server_backend/cmd/app"
	settingsapplication "bigbrother_server_backend/packages/application/settings"
	"bigbrother_server_backend/packages/common/log"
	"bigbrother_server_backend/packages/domain/entity"
	"bigbrother_server_backend/packages/infrastructure/connection"
	"bigbrother_server_backend/packages/infrastructure/database/sqlite"
	"bigbrother_server_backend/packages/infrastructure/firewall"
	"bigbrother_server_backend/packages/infrastructure/notification"
	"bigbrother_server_backend/packages/infrastructure/operators"
	"bigbrother_server_backend/packages/infrastructure/pending"
	"bigbrother_server_backend/packages/infrastructure/secretfs"
	"bigbrother_server_backend/packages/infrastructure/tlsutil"
	"bigbrother_server_backend/packages/presentation/discovery"
	"bigbrother_server_backend/packages/presentation/rpc"
	"fmt"
	"os"
	"os/signal"
	"path/filepath"
	"strconv"
	"sync"
	"syscall"
	"time"

	"github.com/abaxoth0/Ain/logger"
)

var productVersion = "development"

var mainLogger = logger.NewSource("MAIN", log.DefaultLogger)

const frontendPipePath = `\\.\pipe\BigBrother.Server.Frontend`
const frontendPipeBufSize = 65536
const defaultBackendPort = 1984
const serviceName = "BigBrother Server"

func main() {
	if len(os.Args) > 1 {
		var err error
		switch os.Args[1] {
		case "--version":
			fmt.Println("BigBrother Server Daemon " + productVersion)
		case "--configure-operators":
			err = operators.Configure(serviceName, log.Directory())
		case "--check-operator", "--add-operator":
			if len(os.Args) != 3 {
				os.Exit(2)
			}
			if os.Args[1] == "--check-operator" {
				_, err = operators.ResolveUser(os.Args[2])
			} else {
				err = operators.AddUser(os.Args[2])
			}
		case "--remove-operators":
			err = operators.Remove()
		default:
			run()
			return
		}
		if err != nil {
			fmt.Fprintln(os.Stderr, err)
			os.Exit(1)
		}
		return
	}
	run()
}

func run() {
	app.InitDefaults()
	defer func() {
		if err := log.DefaultLogger.Stop(); err != nil {
			fmt.Fprintln(os.Stderr, "Failed to stop logger:", err)
		}
	}()
	mainLogger.Info("Version: "+productVersion, nil)

	dbPath := "bb-server.db"
	if exe, err := os.Executable(); err == nil {
		exeDir := filepath.Dir(exe)
		programData := filepath.Join(os.Getenv("PROGRAMDATA"), "BigBrother")
		if _, err := os.Stat(programData); err == nil {
			dbPath = filepath.Join(programData, "bb-server.db")
		} else {
			dbPath = filepath.Join(exeDir, "bb-server.db")
		}
	}
	securePath, securityErr := secretfs.Prepare(dbPath)
	if securityErr != nil {
		mainLogger.Fatal("Secret storage setup error", securityErr.Error(), nil)
		return
	}
	dbPath = securePath
	if len(os.Args) == 2 && os.Args[1] == "--secure-storage" {
		fmt.Println("Secret storage secured: " + dbPath)
		return
	}
	if len(os.Args) == 2 && os.Args[1] == "--prepare-tls-rotation" {
		tlsDir := filepath.Join(filepath.Dir(dbPath), "tls-next")
		cert, err := tlsutil.LoadOrCreateCert(filepath.Join(tlsDir, "server.crt"), filepath.Join(tlsDir, "server.key"))
		if err != nil {
			mainLogger.Fatal("Could not stage replacement TLS identity", err.Error(), nil)
			return
		}
		fingerprint, _ := tlsutil.Fingerprint(cert)
		fmt.Println("Staged TLS identity:", tlsDir, "SHA-256:", fingerprint)
		return
	}
	tlsCert, err := tlsutil.LoadServerIdentity(dbPath)
	if err != nil {
		mainLogger.Fatal("TLS identity unavailable. Restore data/tls or explicitly stage a replacement with --prepare-tls-rotation", err.Error(), nil)
		return
	}
	mainLogger.Info("Database path: "+dbPath, nil)
	db := sqlite.New(dbPath)
	if err := db.Connect(); err != nil {
		mainLogger.Fatal("Database connection error", err.Error(), nil)
	}
	defer db.Disconnect()
	if err := secretfs.PrivateTree(filepath.Dir(dbPath)); err != nil {
		mainLogger.Fatal("Secret permissions error", err.Error(), nil)
		return
	}

	desktop := notification.NewDesktopNotifier(notification.DeliverWindowsNotification, func(err error) {
		mainLogger.Error("Windows notification failed", err.Error(), nil)
	}, func() (bool, error) {
		value, err := db.GetSetting("windows_notifications_enabled")
		return value != "0", err
	})

	notifMgr := notification.NewManagerWithNotifier(desktop.Notify)
	timerStop := make(chan struct{})
	timerDone := make(chan struct{})
	go func() {
		defer close(timerDone)
		ticker := time.NewTicker(250 * time.Millisecond)
		defer ticker.Stop()
		for {
			select {
			case <-timerStop:
				return
			case <-ticker.C:
				changed, err := db.ExpireWhitelistTimers()
				if err != nil {
					mainLogger.Error("Temporary whitelist expiry failed", err.Error(), nil)
				}
				if changed {
					notifMgr.Publish(notification.Event{Type: notification.WhitelistChanged, Data: map[string]string{}})
				}
			}
		}
	}()
	var shutdownOnce sync.Once
	shutdown := func() {
		shutdownOnce.Do(func() {
			close(timerStop)
			<-timerDone
			if _, err := db.ExpireWhitelistTimers(); err != nil {
				mainLogger.Error("Temporary whitelist expiry failed", err.Error(), nil)
			}
			if err := db.SaveWhitelistTimerState(); err != nil {
				mainLogger.Error("Temporary whitelist state save failed", err.Error(), nil)
			}
			desktop.Close()
		})
	}
	defer shutdown()

	connManager := connection.NewMemoryResidentConnectionManagerWithDisconnectHandler(func(user entity.User) {
		notifMgr.Publish(notification.Event{Type: notification.UserDisconnected, Data: map[string]string{"name": user.Name, "addr": user.Addr}})
	})

	pendingUsersStorage := pending.NewUserStorage()

	tlsConfig, err := tlsutil.ServerConfig(tlsCert)
	if err != nil {
		mainLogger.Fatal("TLS configuration error", err.Error(), nil)
	}

	backendServer := rpc.NewServer(
		"Backend",
		rpc.NewBackendHandler(db, connManager, pendingUsersStorage, notifMgr),
		&rpc.ServerConfig{
			Network:   rpc.NetworkTCP,
			TLSConfig: tlsConfig,
		},
	)

	fingerprint, err := tlsutil.Fingerprint(tlsCert)
	if err != nil {
		mainLogger.Fatal("TLS fingerprint error", err.Error(), nil)
	}

	frontendServer := rpc.NewServer(
		"Frontend",
		rpc.NewFrontendHandler(db, connManager, pendingUsersStorage, notifMgr, fingerprint),
		&rpc.ServerConfig{
			Network:            rpc.NetworkPipe,
			InputBufferSize:    frontendPipeBufSize,
			OutputBufferSize:   frontendPipeBufSize,
			SecurityDescriptor: operators.PipeSecurity(),
		},
	)

	backendPort := defaultBackendPort
	cliPortSet := false
	for i := 1; i < len(os.Args); i++ {
		if os.Args[i] == "--port" {
			if i+1 >= len(os.Args) {
				mainLogger.Error("Missing --port value", "", nil)
				return
			}
			backendPort, err = settingsapplication.ParseServerPort(os.Args[i+1])
			if err != nil {
				mainLogger.Error("Invalid --port value", err.Error(), nil)
				return
			}
			cliPortSet = true
			i++
		}
	}
	if !cliPortSet {
		if dbPort, err := db.GetSetting("server_port"); err == nil && dbPort != "" {
			backendPort, err = settingsapplication.ParseServerPort(dbPort)
			if err != nil {
				mainLogger.Error("Invalid saved server port", err.Error(), nil)
				return
			}
		}
	}
	publicEnabled, err := settingsapplication.PublicFirewallEnabled(db)
	if err != nil {
		mainLogger.Error("Firewall preference error", err.Error(), nil)
		return
	}
	backendAddr := fmt.Sprintf(":%d", backendPort)
	discoveryListener := discovery.New(db, backendPort)

	// TODO make this thread a hypervisor which will track status of those servers and restart them if anything

	if isService() {
		mainLogger.Info("Starting as Windows service...", nil)
		runService(backendAddr, frontendPipePath, discoveryListener, connManager, backendServer, frontendServer, shutdown, publicEnabled)
	} else {
		mainLogger.Info("Starting in console mode...", nil)
		runConsole(backendAddr, frontendPipePath, discoveryListener, backendServer, frontendServer, connManager, publicEnabled)
	}
}

func startAndWait(backendAddr, frontendPipePath string, discoveryListener *discovery.Listener, backendServer, frontendServer *rpc.Server, connManager *connection.MemoryResidentConnectionManager, stopCh <-chan struct{}) {
	if err := discoveryListener.Start(); err != nil {
		mainLogger.Fatal("Discovery listener error", err.Error(), nil)
	}

	go func() {
		if err := frontendServer.Start(frontendPipePath); err != nil {
			mainLogger.Fatal("Frontend RPC Handler error", err.Error(), nil)
		}
	}()

	mainLogger.Info("Backend TCP address: "+backendAddr, nil)
	go func() {
		if err := backendServer.Start(backendAddr); err != nil {
			mainLogger.Fatal("Backend RPC Handler error", err.Error(), nil)
		}
	}()

	<-stopCh
	mainLogger.Info("Shutting down servers...", nil)
	discoveryListener.Stop()
	frontendServer.Stop(0)
	backendServer.Stop(0)
	connManager.Stop()
}

func runConsole(backendAddr, frontendPipePath string, discoveryListener *discovery.Listener, backendServer, frontendServer *rpc.Server, connManager *connection.MemoryResidentConnectionManager, publicEnabled bool) {
	if err := configureFirewall(backendAddr, publicEnabled); err != nil {
		mainLogger.Error("Firewall setup failed", err.Error(), nil)
		return
	}
	sigCh := make(chan os.Signal, 1)
	signal.Notify(sigCh, os.Interrupt, syscall.SIGTERM)
	stopCh := make(chan struct{}, 1)
	go func() {
		<-sigCh
		close(stopCh)
	}()
	startAndWait(backendAddr, frontendPipePath, discoveryListener, backendServer, frontendServer, connManager, stopCh)
}

func configureFirewall(backendAddr string, publicEnabled bool) error {
	port, err := strconv.Atoi(backendAddr[1:])
	if err != nil {
		return err
	}
	exe, err := os.Executable()
	if err != nil {
		return err
	}
	return firewall.Sync(exe, port, discovery.Port, publicEnabled)
}
