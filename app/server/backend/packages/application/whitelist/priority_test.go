package whitelistapplication

import (
	"bigbrother_server_backend/packages/domain/entity"
	"reflect"
	"testing"
)

func TestNormalizePriorities(t *testing.T) {
	for _, tc := range []struct {
		name        string
		input, want []string
	}{
		{"legacy", []string{"example.com", "!blocked.com"}, []string{"example.com", "!blocked.com"}},
		{"default", []string{"# comment", "", "[10]", "GitHub.com", "!gist.github.com", "[20]other.org", "[0]base.org"}, []string{"[10]github.com", "[10]!gist.github.com", "[20]other.org", "base.org"}},
		{"first rule prefix", []string{"[10]example.com", "other.org"}, []string{"[10]example.com", "other.org"}},
		{"zero", []string{"[0]", "[000]EXAMPLE.com", "[00010] !other.org:443"}, []string{"example.com", "[10]!other.org:443"}},
		{"only default", []string{"[10]", "# no rules"}, []string{}},
		{"max", []string{"[2147483647]example.com"}, []string{"[2147483647]example.com"}},
	} {
		t.Run(tc.name, func(t *testing.T) {
			entries := []*entity.WhitelistEntry{}
			for _, text := range tc.input {
				entries = append(entries, &entity.WhitelistEntry{Value: text})
			}
			rules, err := NormalizePriorities(entries)
			if err != nil {
				t.Fatal(err)
			}
			got := []string{}
			for _, rule := range rules {
				got = append(got, rule.Value)
			}
			if !reflect.DeepEqual(got, tc.want) {
				t.Fatalf("got %v, want %v", got, tc.want)
			}
			for i, entry := range entries {
				if entry.Value != tc.input[i] {
					t.Fatal("normalization changed saved source text")
				}
			}
		})
	}
	for _, input := range [][]string{
		{"example.com", "[10]"}, {"[10]", "[20]"}, {"[]example.com"}, {"[default 10]"},
		{"[-1]example.com"}, {"[+1]example.com"}, {"[2147483648]example.com"},
		{"[99999999999999999999999]example.com"}, {"[10example.com"}, {"[1][2]example.com"}, {"![10]example.com"},
	} {
		entries := []*entity.WhitelistEntry{}
		for _, text := range input {
			entries = append(entries, &entity.WhitelistEntry{Value: text})
		}
		if _, err := NormalizePriorities(entries); err == nil {
			t.Fatalf("accepted malformed policy: %v", input)
		}
	}
}

func TestNormalizeInheritedDefaultsIndependently(t *testing.T) {
	entries := []*entity.WhitelistEntry{
		{WhitelistID: "child", Value: "[10]"}, {WhitelistID: "child", Value: "child.org"},
		{WhitelistID: "parent", Value: "[20]"}, {WhitelistID: "parent", Value: "parent.org"},
		{WhitelistID: "child", Value: "[0]base.org"},
	}
	got, err := NormalizePriorities(entries)
	if err != nil {
		t.Fatal(err)
	}
	if len(got) != 3 || got[0].Value != "[10]child.org" || got[1].Value != "[20]parent.org" || got[2].Value != "base.org" {
		t.Fatalf("scope leaked: %+v", got)
	}
}

func TestPriorityRevisionMatchesFirewallReadback(t *testing.T) {
	entries := []*entity.WhitelistEntry{
		{Value: "!github.com:443"},
		{Value: "[10]github.com:443"},
		{Value: "[20]!gist.github.com"},
	}
	if got := Revision(entries); got != "1726c205c31a04702c2a8c24b174e7d683ba7ac257a564e892010cb6afbabdee" {
		t.Fatalf("priority revision differs from client: %s", got)
	}
}

func TestIPv6Composition(t *testing.T) {
	snapshot := &entity.WhitelistSnapshot{
		Lists: []*entity.Whitelist{{ID: "a", Name: "base", IsActive: true}, {ID: "b", Name: "extra", IsActive: true}},
		EntriesByList: map[string][]*entity.WhitelistEntry{
			"a": {
				{WhitelistID: "a", Value: "[7]"},
				{WhitelistID: "a", Value: "[2001:0DB8:0:0::1]:443"},
				{WhitelistID: "a", Value: "[::1]"},
				{WhitelistID: "a", Value: "[0]![2001:db8::2]:{100-120|443}"},
			},
			"b": {
				{WhitelistID: "b", Value: "[7][2001:db8::1]:443"},
				{WhitelistID: "b", Value: "[9]![2001:db8::01]:443"},
			},
		},
	}
	details := Details(snapshot)
	if details[0].EntryCount != 3 || details[1].EntryCount != 2 {
		t.Fatalf("incorrect IPv6 rule counts: %+v", details)
	}
	composition, err := ComposeSnapshot(snapshot)
	if err != nil {
		t.Fatal(err)
	}
	var values []string
	for _, e := range composition.Entries {
		values = append(values, e.Value)
	}
	want := []string{"![2001:db8::2]:{100-120|443}", "[7][2001:db8::1]:443", "[7][::1]", "[9]![2001:db8::1]:443"}
	if !reflect.DeepEqual(values, want) {
		t.Fatalf("composed rules: %v, want %v", values, want)
	}
	conflicts := []entity.WhitelistConflict{{Pattern: "[2001:db8::1]:443", AllowedBy: []string{"base", "extra"}, ExcludedBy: []string{"extra"}, AllowedPriority: 7, ExcludedPriority: 9}}
	if !reflect.DeepEqual(composition.Conflicts, conflicts) {
		t.Fatalf("conflicts: %+v", composition.Conflicts)
	}
	if snapshot.EntriesByList["a"][1].Value != "[2001:0DB8:0:0::1]:443" {
		t.Fatal("rewrote source spelling")
	}
}

func TestInvalidIPv6Rules(t *testing.T) {
	for _, value := range []string{
		"::1", "2001:db8::1:443", "[::1", "[::1]443", "[::1]junk:443", "[[::1]]", "[::1]:", "[::1]:65536", "[::1]:{2-1}",
		"![fe80::1%12]", "[fe80::1%en0]", "[::ffff:192.0.2.1]", "[::ffff:c000:201]", "[192.0.2.1]", "[1]![2]host", "[bad:host]", "[2001:::1]", "[::1]/128",
	} {
		if _, err := NormalizePriorities([]*entity.WhitelistEntry{{Value: value}}); err == nil {
			t.Errorf("accepted %q", value)
		}
		if validRuleBody(value) {
			t.Errorf("counted %q", value)
		}
	}
}
