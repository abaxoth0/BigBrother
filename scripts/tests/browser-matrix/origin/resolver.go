package main

import (
	"encoding/binary"
	"io"
	"log"
	"net"
	"strings"
	"time"

	"golang.org/x/net/dns/dnsmessage"
)

// Serve only the private test zone. Never forward a guest query.
func answer(query []byte, transport string, https []byte) []byte {
	var request dnsmessage.Message
	if request.Unpack(query) != nil || request.Response || request.OpCode != 0 || len(request.Questions) != 1 {
		return nil
	}
	q := request.Questions[0]
	name := strings.TrimSuffix(strings.ToLower(q.Name.String()), ".")
	response := dnsmessage.Message{
		Header:    dnsmessage.Header{ID: request.ID, Response: true, Authoritative: true, RecursionDesired: request.RecursionDesired},
		Questions: request.Questions,
	}
	if https != nil && (name == "allow.bbqual.test" || name == "_28443._https.allow.bbqual.test") && q.Type == dnsmessage.TypeHTTPS && q.Class == dnsmessage.ClassINET {
		emit(map[string]any{"kind": "ech-config", "host": name})
		response.Answers = []dnsmessage.Resource{{
			Header: dnsmessage.ResourceHeader{Name: q.Name, Class: q.Class, TTL: 60},
			Body: &dnsmessage.HTTPSResource{SVCBResource: dnsmessage.SVCBResource{
				Priority: 1, Target: dnsmessage.MustNewName("allow.bbqual.test."),
				Params: []dnsmessage.SVCParam{
					{Key: dnsmessage.SVCParamALPN, Value: []byte{2, 'h', '2'}},
					{Key: dnsmessage.SVCParamPort, Value: binary.BigEndian.AppendUint16(nil, 28443)},
					{Key: dnsmessage.SVCParamECH, Value: https},
				},
			}},
		}}
	} else if !allowed(name) && name != "unlisted.test" {
		response.RCode = dnsmessage.RCodeNameError
	} else {
		emit(map[string]any{"kind": "dns", "host": name, "transport": transport, "type": int(q.Type)})
		ip := net.ParseIP(addr)
		if q.Class == dnsmessage.ClassINET {
			header := dnsmessage.ResourceHeader{Name: q.Name, Class: q.Class, TTL: 180}
			switch {
			case q.Type == dnsmessage.TypeA && ip.To4() != nil:
				response.Answers = []dnsmessage.Resource{{Header: header, Body: &dnsmessage.AResource{A: [4]byte(ip.To4())}}}
			case q.Type == dnsmessage.TypeAAAA && ip.To4() == nil && ip.To16() != nil:
				response.Answers = []dnsmessage.Resource{{Header: header, Body: &dnsmessage.AAAAResource{AAAA: [16]byte(ip.To16())}}}
			}
		}
	}
	reply, err := response.Pack()
	if err != nil {
		return nil
	}
	return reply
}

func serveQueries(connection net.Conn) {
	defer connection.Close()
	if !connection.RemoteAddr().(*net.TCPAddr).IP.Equal(net.ParseIP(guest)) {
		return
	}
	connection.SetDeadline(time.Now().Add(10 * time.Second))
	for {
		var n uint16
		if binary.Read(connection, binary.BigEndian, &n) != nil || n > 4096 {
			return
		}
		buf := make([]byte, n)
		if _, err := io.ReadFull(connection, buf); err != nil {
			return
		}
		reply := answer(buf, "tcp", nil)
		if reply == nil {
			return
		}
		if _, err := connection.Write(binary.BigEndian.AppendUint16(nil, uint16(len(reply)))); err != nil {
			return
		}
		if _, err := connection.Write(reply); err != nil {
			return
		}
	}
}

func startResolver(host string) {
	ip := net.ParseIP(host)
	if !ip.IsPrivate() || (ip.To4() == nil) != (net.ParseIP(guest).To4() == nil) {
		log.Fatal("Need a private fixture resolver address in the guest address family")
	}
	endpoint := net.JoinHostPort(host, "53")
	udp, err := net.ListenUDP("udp", &net.UDPAddr{IP: ip, Port: 53})
	if err != nil {
		log.Fatal(err)
	}
	tcp, err := net.Listen("tcp", endpoint)
	if err != nil {
		log.Fatal(err)
	}
	go func() {
		for {
			c, err := tcp.Accept()
			if err != nil {
				log.Fatal(err)
			}
			go serveQueries(c)
		}
	}()
	go func() {
		buf := make([]byte, 4096)
		for {
			n, peer, err := udp.ReadFromUDP(buf)
			if err != nil {
				log.Fatal(err)
			}
			if !peer.IP.Equal(net.ParseIP(guest)) {
				continue
			}
			if reply := answer(buf[:n], "udp", nil); reply != nil {
				udp.WriteToUDP(reply, peer)
			}
		}
	}()
}
