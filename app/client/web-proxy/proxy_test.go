package main

import (
	"context"
	"crypto/tls"
	"crypto/x509"
	"io"
	"net"
	"net/http"
	"net/http/httptest"
	"net/netip"
	"net/url"
	"strconv"
	"sync/atomic"
	"testing"
	"time"

	"golang.org/x/crypto/ocsp"
)

func checkStaple(t *testing.T, issuer, leaf *x509.Certificate, staple []byte) {
	t.Helper()
	status, err := ocsp.ParseResponseForCert(staple, leaf, issuer)
	if err != nil {
		t.Fatalf("invalid OCSP staple for %s: %v", leaf.SerialNumber, err)
	}
	now := time.Now()
	if status.Status != ocsp.Good || status.ThisUpdate.After(now) || !now.Before(status.NextUpdate) ||
		status.ThisUpdate.Before(leaf.NotBefore) || status.NextUpdate.After(leaf.NotAfter) {
		t.Fatalf("invalid status %d or validity interval %s to %s", status.Status, status.ThisUpdate, status.NextUpdate)
	}
}

func TestManagedHTTPS(t *testing.T) {
	// Bind the origin to a local interface address because the production
	// proxy excludes loopback and link-local destinations.
	addrs, err := net.InterfaceAddrs()
	if err != nil {
		t.Fatal(err)
	}
	var addr netip.Addr
	for _, iface := range addrs {
		prefix, e := netip.ParsePrefix(iface.String())
		if e == nil && prefix.Addr().Is4() && prefix.Addr().IsGlobalUnicast() {
			addr = prefix.Addr()
			break
		}
	}
	if !addr.IsValid() {
		t.Skip("requires an IPv4 interface")
	}
	upCA, err := newAuthority()
	if err != nil {
		t.Fatal(err)
	}
	upCert, err := upCA.leaf("allowed.test")
	if err != nil {
		t.Fatal(err)
	}
	var hits atomic.Int32
	origin := httptest.NewUnstartedServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) { hits.Add(1); io.WriteString(w, "allowed origin") }))
	origin.Listener.Close()
	origin.Listener, err = net.Listen("tcp4", net.JoinHostPort(addr.String(), "0"))
	if err != nil {
		t.Fatal(err)
	}
	origin.TLS = &tls.Config{Certificates: []tls.Certificate{*upCert}}
	origin.StartTLS()
	defer origin.Close()
	port := origin.Listener.Addr().(*net.TCPAddr).Port
	roots := x509.NewCertPool()
	roots.AddCert(upCA.cert)
	localCA, err := newAuthority()
	if err != nil {
		t.Fatal(err)
	}
	inspection := &proxy{ca: localCA, roots: &tls.Config{RootCAs: roots},
		resolve: func(context.Context, string, string) ([]netip.Addr, error) { return []netip.Addr{addr}, nil },
		check: func(_ context.Context, host string, ip netip.Addr, p int) bool {
			return host == "allowed.test" && ip == addr && p == port
		},
	}
	server := httptest.NewServer(inspection)
	defer server.Close()
	endpoint, _ := url.Parse(server.URL)
	clientRoots := x509.NewCertPool()
	clientRoots.AddCert(localCA.cert)
	client := http.Client{Transport: &http.Transport{Proxy: http.ProxyURL(endpoint), TLSClientConfig: &tls.Config{RootCAs: clientRoots}}}
	get := func(host string) (string, int, error) {
		resp, err := client.Get("https://" + net.JoinHostPort(host, strconv.Itoa(port)) + "/")
		if err != nil {
			return "", 0, err
		}
		defer resp.Body.Close()
		checkStaple(t, localCA.cert, resp.TLS.PeerCertificates[0], resp.TLS.OCSPResponse)
		data, err := io.ReadAll(resp.Body)
		return string(data), resp.StatusCode, err
	}
	if body, status, err := get("allowed.test"); err != nil || status != 200 || body != "allowed origin" {
		t.Fatalf("allowed site: %q %d %v", body, status, err)
	}
	if _, _, err := get("other.test"); err == nil {
		t.Fatal("unlisted website on the same address was accepted")
	}
	inspection.roots = &tls.Config{RootCAs: x509.NewCertPool()}
	if _, status, err := get("allowed.test"); err != nil || status != http.StatusBadGateway {
		t.Fatalf("untrusted upstream: %d %v", status, err)
	}
	if hits.Load() != 1 {
		t.Fatalf("origin served %d requests", hits.Load())
	}
}

func TestAuthorityPersistence(t *testing.T) {
	ca, err := newAuthority()
	if err != nil {
		t.Fatal(err)
	}
	data, err := ca.encode()
	if err != nil {
		t.Fatal(err)
	}
	reloaded, err := decodeAuthority(data)
	if err != nil || !reloaded.cert.Equal(ca.cert) {
		t.Fatal("could not reopen machine identity", err)
	}
	for _, host := range []string{"allowed.test", "192.0.2.1"} {
		pair, err := reloaded.leaf(host)
		if err != nil {
			t.Fatal(err)
		}
		leaf, err := x509.ParseCertificate(pair.Certificate[0])
		if err != nil {
			t.Fatal(err)
		}
		checkStaple(t, ca.cert, leaf, pair.OCSPStaple)
	}
	if _, err := decodeAuthority([]byte("invalid")); err == nil {
		t.Fatal("invalid CA was accepted")
	}
}
