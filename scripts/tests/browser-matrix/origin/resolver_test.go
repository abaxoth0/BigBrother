package main

import (
	"bytes"
	"encoding/binary"
	"net/http/httptest"
	"testing"

	"golang.org/x/net/dns/dnsmessage"
)

func question(t *testing.T, name string, kind dnsmessage.Type) []byte {
	t.Helper()
	message := dnsmessage.Message{Header: dnsmessage.Header{ID: 456, RecursionDesired: true},
		Questions: []dnsmessage.Question{{Name: dnsmessage.MustNewName(name + "."), Type: kind, Class: dnsmessage.ClassINET}}}
	query, err := message.Pack()
	if err != nil {
		t.Fatal(err)
	}
	return query
}

func TestPrivateZone(t *testing.T) {
	old := addr
	addr = "192.0.2.1"
	defer func() { addr = old }()
	for _, name := range []string{"allow.bbqual.test", "deny.bbqual.test", "unlisted.test", "other.test"} {
		var reply dnsmessage.Message
		if err := reply.Unpack(answer(question(t, name, dnsmessage.TypeA), "udp", nil)); err != nil {
			t.Fatal(err)
		}
		if !reply.Response || reply.ID != 456 {
			t.Fatal(reply.Header)
		}
		if name == "other.test" {
			if reply.RCode != dnsmessage.RCodeNameError || len(reply.Answers) > 0 {
				t.Fatal(reply)
			}
		} else if len(reply.Answers) != 1 || reply.Answers[0].Body.(*dnsmessage.AResource).A != [4]byte{192, 0, 2, 1} {
			t.Fatalf("unexpected fixture address for %s", name)
		}
	}
	if answer([]byte{0}, "udp", nil) != nil {
		t.Fatal("malformed DNS input accepted")
	}
}

func TestPrivateECH(t *testing.T) {
	key, err := fixtureKey()
	if err != nil {
		t.Fatal(err)
	}
	query := question(t, "allow.bbqual.test", 65)
	var reply dnsmessage.Message
	if err = reply.Unpack(answer(query, "udp", nil)); err != nil || len(reply.Answers) > 0 {
		t.Fatal("ordinary fixture published ECH")
	}
	req := httptest.NewRequest("POST", "https://localhost/dns-query", bytes.NewReader(query))
	req.RemoteAddr = "127.0.0.1:1234"
	w := httptest.NewRecorder()
	dohHandler(key)(w, req)
	if err = reply.Unpack(w.Body.Bytes()); err != nil || len(reply.Answers) != 1 {
		t.Fatal("missing ECH response", err)
	}
	rr := reply.Answers[0].Body.(*dnsmessage.HTTPSResource)
	list, ok := rr.GetParam(dnsmessage.SVCParamECH)
	if !ok || len(list) < 2 || int(binary.BigEndian.Uint16(list)) != len(list)-2 || !bytes.Equal(list[2:], key.Config) {
		t.Fatal("bad ECHConfigList")
	}
}

func TestIPv6OnlyZone(t *testing.T) {
	old := addr
	addr = "fd42:bb:16::10"
	defer func() { addr = old }()
	for _, kind := range []dnsmessage.Type{dnsmessage.TypeA, dnsmessage.TypeAAAA} {
		var reply dnsmessage.Message
		if err := reply.Unpack(answer(question(t, "allow.bbqual.test", kind), "udp", nil)); err != nil || reply.RCode != dnsmessage.RCodeSuccess {
			t.Fatal(err, reply)
		}
		if kind == dnsmessage.TypeA {
			if len(reply.Answers) != 0 {
				t.Fatal("IPv4 fallback", reply)
			}
		} else if len(reply.Answers) != 1 || reply.Answers[0].Body.(*dnsmessage.AAAAResource).AAAA != [16]byte{0xfd, 0x42, 0, 0xbb, 0, 0x16, 15: 0x10} {
			t.Fatal(reply)
		}
	}
}
