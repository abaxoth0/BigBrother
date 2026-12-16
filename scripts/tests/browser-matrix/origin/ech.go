package main

import (
	"crypto/ecdh"
	"crypto/rand"
	"crypto/tls"
	"encoding/base64"
	"encoding/binary"
	"io"
	"net/http"

	"golang.org/x/crypto/cryptobyte"
)

// One per-run X25519 ECH key. The key never leaves the private TLS server.
func fixtureKey() (tls.EncryptedClientHelloKey, error) {
	key, err := ecdh.X25519().GenerateKey(rand.Reader)
	if err != nil {
		return tls.EncryptedClientHelloKey{}, err
	}
	var config cryptobyte.Builder
	config.AddUint16(0xfe0d)
	config.AddUint16LengthPrefixed(func(b *cryptobyte.Builder) {
		b.AddUint8(1)
		b.AddUint16(0x0020)
		b.AddUint16LengthPrefixed(func(pub *cryptobyte.Builder) { pub.AddBytes(key.PublicKey().Bytes()) })
		b.AddUint16LengthPrefixed(func(suites *cryptobyte.Builder) {
			suites.AddUint16(1) // HKDF-SHA256
			suites.AddUint16(1) // AES-128-GCM
		})
		b.AddUint8(64)
		b.AddUint8LengthPrefixed(func(public *cryptobyte.Builder) { public.AddBytes([]byte("deny.bbqual.test")) })
		b.AddUint16(0)
	})
	raw, err := config.Bytes()
	return tls.EncryptedClientHelloKey{Config: raw, PrivateKey: key.Bytes(), SendAsRetry: true}, err
}

// The private resolver advertises ECH only to the isolated ECH policy controls.
func dohHandler(key tls.EncryptedClientHelloKey) http.HandlerFunc {
	list := append(binary.BigEndian.AppendUint16(nil, uint16(len(key.Config))), key.Config...)
	return func(w http.ResponseWriter, r *http.Request) {
		if !remoteOK(r) || r.URL.Path != "/dns-query" {
			http.NotFound(w, r)
			return
		}
		var query []byte
		var err error
		switch r.Method {
		case http.MethodGet:
			query, err = base64.RawURLEncoding.DecodeString(r.URL.Query().Get("dns"))
		case http.MethodPost:
			query, err = io.ReadAll(http.MaxBytesReader(w, r.Body, 4096))
		default:
			w.WriteHeader(http.StatusMethodNotAllowed)
			return
		}
		if err != nil || len(query) > 4096 {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		response := answer(query, "doh", list)
		if response == nil {
			w.WriteHeader(http.StatusBadRequest)
			return
		}
		w.Header().Set("Content-Type", "application/dns-message")
		w.Header().Set("Cache-Control", "no-store")
		w.Write(response)
	}
}
