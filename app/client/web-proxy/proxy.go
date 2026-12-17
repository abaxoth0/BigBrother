package main

import (
	"bufio"
	"context"
	"crypto/tls"
	"errors"
	"net"
	"net/http"
	"net/http/httputil"
	"net/netip"
	"strconv"
	"strings"
	"sync"
	"time"
)

const listenAddress = "127.0.0.1:28194"

type proxy struct {
	slots   chan struct{}
	ca      *authority
	resolve func(context.Context, string, string) ([]netip.Addr, error)
	check   func(context.Context, string, netip.Addr, int) bool
	roots   *tls.Config
}

type destination struct {
	host string
	port int
}

func parseDestination(authority string, defaultPort int) (destination, error) {
	host, portText, err := net.SplitHostPort(authority)
	port := defaultPort
	if err != nil {
		host = authority
	} else {
		port, err = strconv.Atoi(portText)
		if err != nil || port < 1 || port > 65535 {
			return destination{}, errors.New("invalid port")
		}
	}
	host = strings.ToLower(strings.TrimSuffix(host, "."))
	if len(host) == 0 || len(host) > 253 {
		return destination{}, errors.New("invalid hostname")
	}
	for _, label := range strings.Split(host, ".") {
		if len(label) == 0 || len(label) > 63 || label[0] == '-' || label[len(label)-1] == '-' {
			return destination{}, errors.New("invalid hostname")
		}
		for _, ch := range label {
			if !(ch >= 'a' && ch <= 'z' || ch >= '0' && ch <= '9' || ch == '-') {
				return destination{}, errors.New("invalid hostname")
			}
		}
	}
	return destination{host, port}, nil
}

// Resolve once, authorize the requested name and concrete address together,
// and dial exactly that address. The transport still verifies TLS for the name.
func (p *proxy) endpoint(ctx context.Context, d destination) (string, bool) {
	ips, err := p.resolve(ctx, "ip4", d.host)
	if err != nil {
		return "", false
	}
	for _, ip := range ips {
		ip = ip.Unmap()
		if ip.Is4() && ip.IsGlobalUnicast() && p.check(ctx, d.host, ip, d.port) {
			return net.JoinHostPort(ip.String(), strconv.Itoa(d.port)), true
		}
	}
	return "", false
}

func (p *proxy) forward(w http.ResponseWriter, r *http.Request, d destination, scheme string) {
	if r.Method == http.MethodConnect || r.Header.Get("Upgrade") != "" || r.URL.User != nil {
		http.Error(w, "Unsupported proxy request", http.StatusBadRequest)
		return
	}
	endpoint, ok := p.endpoint(r.Context(), d)
	if !ok {
		http.Error(w, "Destination denied", http.StatusForbidden)
		return
	}
	tr := &http.Transport{
		DisableKeepAlives: true, DisableCompression: true,
		TLSHandshakeTimeout: 10 * time.Second, ResponseHeaderTimeout: 30 * time.Second,
		DialContext: func(ctx context.Context, network, _ string) (net.Conn, error) {
			return (&net.Dialer{Timeout: 10 * time.Second}).DialContext(ctx, "tcp4", endpoint)
		},
		TLSClientConfig: p.roots,
	}
	defer tr.CloseIdleConnections()
	host := net.JoinHostPort(d.host, strconv.Itoa(d.port))
	rp := &httputil.ReverseProxy{Transport: tr, Rewrite: func(req *httputil.ProxyRequest) {
		req.Out.URL.Scheme = scheme
		req.Out.URL.Host = host
		req.Out.Host = host
	}}
	rp.ServeHTTP(w, r)
}

func (p *proxy) ServeHTTP(w http.ResponseWriter, r *http.Request) {
	if p.slots != nil {
		select {
		case p.slots <- struct{}{}:
			defer func() { <-p.slots }()
		default:
			http.Error(w, "Proxy busy", http.StatusServiceUnavailable)
			return
		}
	}
	if r.Method != http.MethodConnect {
		d, err := parseDestination(r.URL.Host, 80)
		if err != nil || r.URL.Scheme != "http" {
			http.Error(w, "Explicit HTTP proxy request required", 400)
			return
		}
		p.forward(w, r, d, "http")
		return
	}
	d, err := parseDestination(r.Host, 443)
	if err != nil {
		http.Error(w, "Invalid destination", 400)
		return
	}
	if _, ok := p.endpoint(r.Context(), d); !ok {
		http.Error(w, "Destination denied", 403)
		return
	}
	leaf, err := p.ca.leaf(d.host)
	if err != nil {
		http.Error(w, "Proxy identity unavailable", 503)
		return
	}
	conn, buf, err := http.NewResponseController(w).Hijack()
	if err != nil {
		return
	}
	defer conn.Close()
	conn.SetDeadline(time.Now().Add(15 * time.Second))
	if _, err = buf.WriteString("HTTP/1.1 200 Connection Established\r\n\r\n"); err != nil || buf.Flush() != nil {
		return
	}
	stream := tls.Server(&bufferedConn{conn, buf.Reader}, &tls.Config{
		MinVersion: tls.VersionTLS12, NextProtos: []string{"http/1.1"},
		GetCertificate: func(hello *tls.ClientHelloInfo) (*tls.Certificate, error) {
			if hello.ServerName != "" && !strings.EqualFold(hello.ServerName, d.host) {
				return nil, errors.New("TLS server name mismatch")
			}
			return leaf, nil
		},
	})
	if err = stream.HandshakeContext(r.Context()); err != nil {
		return
	}
	// A single request per tunnel bounds policy lifetime and keeps its
	// authority bound to CONNECT, TLS, Host, and the verified upstream.
	server := httpServer(http.HandlerFunc(func(out http.ResponseWriter, inner *http.Request) {
		got, err := parseDestination(inner.Host, 443)
		if err != nil || got != d || inner.URL.IsAbs() {
			http.Error(out, "Authority mismatch", 421)
			return
		}
		p.forward(out, inner, d, "https")
	}))
	server.SetKeepAlivesEnabled(false)
	l := &oneConnListener{conn: stream, done: make(chan struct{})}
	defer l.Close()
	server.Serve(l)
}

func httpServer(handler http.Handler) *http.Server {
	return &http.Server{Handler: handler, ReadHeaderTimeout: 10 * time.Second, ReadTimeout: 2 * time.Minute, WriteTimeout: 2 * time.Minute, IdleTimeout: 30 * time.Second, MaxHeaderBytes: 64 << 10}
}

type bufferedConn struct {
	net.Conn
	r *bufio.Reader
}

func (c *bufferedConn) Read(b []byte) (int, error) { return c.r.Read(b) }

type oneConnListener struct {
	conn     net.Conn
	done     chan struct{}
	accepted bool
	once     sync.Once
}

func (l *oneConnListener) Accept() (net.Conn, error) {
	if l.accepted {
		<-l.done
		return nil, net.ErrClosed
	}
	l.accepted = true
	return &closingConn{l.conn, l.Close}, nil
}
func (l *oneConnListener) Addr() net.Addr { return l.conn.LocalAddr() }
func (l *oneConnListener) Close() error   { l.once.Do(func() { close(l.done) }); return nil }

type closingConn struct {
	net.Conn
	finished func() error
}

func (c *closingConn) Close() error { defer c.finished(); return c.Conn.Close() }
