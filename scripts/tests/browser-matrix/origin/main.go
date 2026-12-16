package main

import (
	"context"
	"crypto/tls"
	"encoding/base64"
	"encoding/json"
	"fmt"
	"log"
	"net"
	"net/http"
	"os"
	"slices"
	"strings"
	"sync/atomic"
	"time"

	"github.com/quic-go/quic-go"
	"github.com/quic-go/quic-go/http3"
)

var addr = os.Getenv("BB_MATRIX_HOST")
var guest = os.Getenv("BB_MATRIX_GUEST")

const originPort = "443"

type ctxKey int

var seq atomic.Uint64
var entries = log.New(os.Stdout, "", 0)

func emit(m map[string]any) {
	m["time"] = time.Now().UTC().Format(time.RFC3339Nano)
	b, _ := json.Marshal(m)
	entries.Print(string(b))
}
func allowed(h string) bool {
	return h == "allow.bbqual.test" || h == "deny.bbqual.test"
}
func remoteOK(r *http.Request) bool {
	h, _, e := net.SplitHostPort(r.RemoteAddr)
	return e == nil && (net.ParseIP(h).Equal(net.ParseIP(addr)) || net.ParseIP(h).Equal(net.ParseIP(guest)) || net.ParseIP(h).IsLoopback())
}
func origin(w http.ResponseWriter, r *http.Request) {
	host := strings.Split(r.Host, ":")[0]
	if !remoteOK(r) || !allowed(host) {
		http.Error(w, "unknown fixture", 404)
		return
	}
	sni := ""
	if r.TLS != nil {
		sni = r.TLS.ServerName
	}
	line := map[string]any{
		"kind": "origin", "address": addr, "host": host, "path": r.URL.Path, "token": r.URL.Query().Get("token"),
		"connection": r.Context().Value(ctxKey(0)), "protocol": r.Proto, "sni": sni,
	}
	if r.TLS != nil {
		line["tls"] = tls.VersionName(r.TLS.Version)
		line["ech_accepted"] = r.TLS.ECHAccepted
	}
	emit(line)
	w.Header().Set("Cache-Control", "no-store")
	if r.TLS != nil {
		w.Header().Set("Alt-Svc", `h3=":443"; ma=60`)
	}
	if r.URL.Path == "/pixel.png" {
		pixel, _ := base64.StdEncoding.DecodeString("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGOQaHD4DwADZAHY4hyFrAAAAABJRU5ErkJggg==")
		w.Header().Set("Content-Type", "image/png")
		w.Write(pixel)
		return
	}
	if r.URL.Path == "/" {
		w.Header().Set("Content-Type", "text/html; charset=utf-8")
		fmt.Fprint(w, "<!doctype html><meta charset=utf-8><title>Shared IP test</title><p>Shared IP test origin</p>")
		return
	}
	w.Header().Set("Content-Type", "application/json")
	json.NewEncoder(w).Encode(line)
}
func main() {
	hostIP, guestIP := net.ParseIP(addr), net.ParseIP(guest)
	if !hostIP.IsPrivate() || !guestIP.IsPrivate() || (hostIP.To4() == nil) != (guestIP.To4() == nil) {
		log.Fatal("Set BB_MATRIX_HOST and BB_MATRIX_GUEST to private addresses of the same family")
	}
	if resolver := os.Getenv("BB_MATRIX_DNS"); resolver != "" {
		startResolver(resolver)
	}
	cert, e := tls.LoadX509KeyPair("leaf.pem", "leaf.key")
	if e != nil {
		panic(e)
	}
	cfg := &tls.Config{
		Certificates: []tls.Certificate{cert}, MinVersion: tls.VersionTLS12,
		GetConfigForClient: func(hello *tls.ClientHelloInfo) (*tls.Config, error) {
			if allowed(hello.ServerName) {
				emit(map[string]any{"kind": "hello", "connection": hello.Context().Value(ctxKey(0)),
					"sni": hello.ServerName, "ech_extension": slices.Contains(hello.Extensions, uint16(0xfe0d))})
			}
			return nil, nil
		},
	}
	httpCfg := func(port string, handler http.Handler, tag string) *http.Server {
		return &http.Server{
			Addr: net.JoinHostPort(addr, port), TLSConfig: cfg.Clone(), Handler: handler,
			ReadHeaderTimeout: 10 * time.Second, ConnContext: func(ctx context.Context, c net.Conn) context.Context {
				return context.WithValue(ctx, ctxKey(0), fmt.Sprintf("%s-%d", tag, seq.Add(1)))
			}}
	}
	if os.Getenv("BB_MATRIX_ECH") == "1" {
		key, err := fixtureKey()
		if err != nil {
			log.Fatal(err)
		}
		doh := httpCfg("28444", dohHandler(key), "doh")
		target := httpCfg("28443", http.HandlerFunc(origin), "ech")
		target.TLSConfig.MinVersion = tls.VersionTLS13
		target.TLSConfig.EncryptedClientHelloKeys = []tls.EncryptedClientHelloKey{key}
		go func() { log.Fatal(doh.ListenAndServeTLS("", "")) }()
		log.Fatal(target.ListenAndServeTLS("", ""))
	}
	h3 := &http3.Server{
		Addr: net.JoinHostPort(addr, originPort), TLSConfig: cfg.Clone(), Handler: http.HandlerFunc(origin),
		ConnContext: func(ctx context.Context, c *quic.Conn) context.Context {
			return context.WithValue(ctx, ctxKey(0), fmt.Sprintf("quic-%d", seq.Add(1)))
		}}
	go func() { log.Fatal(h3.ListenAndServe()) }()
	go func() { log.Fatal(httpCfg("80", http.HandlerFunc(origin), "http").ListenAndServe()) }()
	log.Fatal(httpCfg(originPort, http.HandlerFunc(origin), "tcp").ListenAndServeTLS("", ""))
}
