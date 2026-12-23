package updates

import (
	"encoding/json"
	"strings"
	"testing"
)

func releasePackage(version, kind, digest string) *Package {
	name := "BigBrother-" + version + "-Client-" + kind + ".exe"
	return &Package{Manifest: Manifest{Version: version, File: name, Location: `\\school\updates\` + name,
		Size: 32768, SHA256: strings.Repeat(digest, 64)}}
}

func releasePublication(version string) Publication {
	root := releasePackage(version, "Update", "a")
	root.PublicationFormat = 2
	bridge := releasePackage(inventoryBridgeVersion, "Update", "d")
	if version == inventoryBridgeVersion {
		bridge.SHA256 = root.SHA256
	}
	return Publication{Package: *root, LegacyBridge: releasePackage(legacyBridgeVersion, "Update", "b"),
		LegacySetup: releasePackage(version, "Setup", "c"), InventoryBridge: bridge}
}

func TestPublicationRoutesHistoricalLayouts(t *testing.T) {
	for _, version := range []string{"3.0.1", "3.12.10", "10.0.0"} {
		data, _ := json.Marshal(releasePublication(version))
		p, err := ParsePublication(string(data))
		if err != nil {
			t.Fatal(err)
		}
		for _, tc := range []struct {
			cmd      string
			observed bool
			want     *Manifest
		}{
			{"GET_CLIENT_UPDATE_DETAILS", false, &p.LegacyBridge.Manifest},
			{"GET_CLIENT_UPDATE", false, &p.LegacyBridge.Manifest},
			{"GET_CLIENT_UPDATE_DETAILS", true, &p.InventoryBridge.Manifest},
			{"GET_CLIENT_UPDATE", true, &p.InventoryBridge.Manifest},
			{"GET_CLIENT_UPDATE_V2", false, &p.Manifest},
			{"GET_CLIENT_UPDATE_V2", true, &p.Manifest},
			{"GET_CLIENT_SETUP_UPDATE", false, &p.LegacySetup.Manifest},
			{"GET_CLIENT_SETUP_UPDATE", true, &p.LegacySetup.Manifest},
		} {
			if got := p.Select(tc.cmd, tc.observed); got != tc.want {
				t.Errorf("%s %s observed=%v: got %+v, want %+v", version, tc.cmd, tc.observed, got, tc.want)
			}
		}
	}
}

func TestPublicationRejectsInvalidRelease(t *testing.T) {
	for name, change := range map[string]func(*Publication){
		"unknown format":             func(p *Publication) { p.PublicationFormat = 3 },
		"missing format":             func(p *Publication) { p.PublicationFormat = 0 },
		"missing legacy bridge":      func(p *Publication) { p.LegacyBridge = nil },
		"missing installer":          func(p *Publication) { p.LegacySetup = nil },
		"missing inventory bridge":   func(p *Publication) { p.InventoryBridge = nil },
		"swapped packages":           func(p *Publication) { p.LegacyBridge, p.LegacySetup = p.LegacySetup, p.LegacyBridge },
		"renamed setup as update":    func(p *Publication) { p.LegacyBridge.SHA256 = p.LegacySetup.SHA256 },
		"swapped reference":          func(p *Publication) { p.LegacySetup.Location = p.Location },
		"wrong release installer":    func(p *Publication) { p.LegacySetup = releasePackage("3.0.0", "Setup", "c") },
		"wrong bridge build":         func(p *Publication) { p.InventoryBridge = releasePackage("3.2.0", "Update", "d") },
		"unknown companion format":   func(p *Publication) { p.LegacySetup.PublicationFormat = 3 },
		"invalid companion metadata": func(p *Publication) { p.LegacyBridge.SHA256 = "" },
		"invalid companion size":     func(p *Publication) { p.LegacySetup.Size = MaxSize + 1 },
		"oversize companion notes": func(p *Publication) {
			p.LegacyBridge.ReleaseNotes = &ReleaseNotes{Version: "Unreleased", Sections: []ReleaseSection{{Kind: "fixed", Items: []string{strings.Repeat("a", MaxMetadataSize)}}}}
		},
		"repacked inventory bridge": func(p *Publication) { p.InventoryBridge.SHA256 = strings.Repeat("1", 64) },
		"mismatched bridge size":    func(p *Publication) { p.InventoryBridge.Size++ },
	} {
		t.Run(name, func(t *testing.T) {
			p := releasePublication("3.0.1")
			change(&p)
			data, _ := json.Marshal(p)
			if _, err := ParsePublication(string(data)); err == nil {
				t.Fatal("accepted invalid publication")
			}
		})
	}
	for _, version := range []string{"3.0.0", "3.0.1.0", "03.0.1", "65535.1.2"} {
		data, _ := json.Marshal(releasePublication(version))
		if _, err := ParsePublication(string(data)); err == nil {
			t.Errorf("accepted release %s", version)
		}
	}
	p := releasePublication("3.2.0")
	data, _ := json.Marshal(p)
	for _, raw := range []string{
		strings.Replace(string(data), `"legacy_setup":{`, `"legacy_setup":{"legacy_bridge":{},`, 1),
		string(data) + "{}",
		strings.Repeat(" ", 4*MaxMetadataSize) + string(data),
	} {
		if _, err := ParsePublication(raw); err == nil {
			t.Fatal("accepted malformed publication")
		}
	}
}

func TestSinglePublicationRoutesAndSetupGuard(t *testing.T) {
	for _, tc := range []struct {
		version               string
		legacyOK, inventoryOK bool
	}{
		{"2.2.0", true, true}, {"3.0.0", false, true}, {"3.0.1", false, true}, {"3.0.2", false, false},
		{"3.0.10", false, false}, {"10.0.0", false, false},
	} {
		data, _ := json.Marshal(releasePackage(tc.version, "Update", "a"))
		p, err := ParsePublication(string(data))
		if err != nil {
			t.Fatal(err)
		}
		if (p.Select("GET_CLIENT_UPDATE", false) != nil) != tc.legacyOK ||
			(p.Select("GET_CLIENT_UPDATE_DETAILS", true) != nil) != tc.inventoryOK ||
			p.Select("GET_CLIENT_SETUP_UPDATE", false) != nil || p.Select("GET_CLIENT_UPDATE_V2", false) == nil {
			t.Errorf("wrong routes for previously published %s", tc.version)
		}
	}
	for _, field := range []string{"file", "location"} {
		m := releasePackage("3.0.1", "Update", "a")
		setup := releasePackage("3.0.1", "Setup", "b")
		if field == "file" {
			m.File = setup.File
		} else {
			m.Location = setup.Location
		}
		data, _ := json.Marshal(m)
		if _, err := ParsePublication(string(data)); err == nil {
			t.Errorf("accepted standalone Setup via %s", field)
		}
	}
}

func TestBundleSourceOnlyBelongsToAdminPublication(t *testing.T) {
	p := releasePublication("3.0.4")
	p.BundleSource = `\\school\updates\release.bbupdate`
	for _, pkg := range []*Package{&p.Package, p.LegacyBridge, p.LegacySetup, p.InventoryBridge} {
		pkg.Location = `\\school\updates\BB-0123456789abcdef01234567\` + pkg.File
	}
	data, _ := json.Marshal(p)
	got, err := ParsePublication(string(data))
	if err != nil || got.BundleSource != p.BundleSource {
		t.Fatalf("missing bundle source: %v", err)
	}
	client, _ := json.Marshal(got.Select("GET_CLIENT_UPDATE_V2", true))
	if strings.Contains(string(client), "bundle_source") || !strings.Contains(string(client), p.File) {
		t.Fatal("client should receive the selected executable only")
	}
	for _, source := range []string{`\\other\updates\release.bbupdate`, `\\school\updates\..\file.bbupdate`, `C:\local.bbupdate`, `\\school\updates\file.exe`, "\\\\school\n.bbupdate", `\\?\C:\file.bbupdate`} {
		p.BundleSource = source
		data, _ := json.Marshal(p)
		if _, err := ParsePublication(string(data)); err == nil {
			t.Errorf("accepted invalid source %q", source)
		}
	}
}

func TestStandalonePublication(t *testing.T) {
	pkg := releasePackage("5.0.0", "Update", "a")
	pkg.PublicationFormat = 3
	pkg.Location = `\\school\updates\BB-0123456789abcdef01234567\` + pkg.File
	pkg.Signature = "signature"
	p := Publication{Package: *pkg, BundleSource: `\\school\updates\new.bbupdate`}
	parse := func() error {
		data, _ := json.Marshal(p)
		_, err := ParsePublication(string(data))
		return err
	}
	if err := parse(); err != nil {
		t.Fatal(err)
	}
	if p.Select("GET_CLIENT_UPDATE_V2", true) != &p.Manifest ||
		p.Select("GET_CLIENT_SETUP_UPDATE", false) != nil || p.Select("GET_CLIENT_UPDATE", true) != nil {
		t.Fatal("incorrect standalone routing")
	}
	p.LegacySetup = pkg
	if parse() == nil {
		t.Fatal("accepted extra package")
	}
	p.LegacySetup = nil
	p.Location = `\\other\share\` + p.File
	if parse() == nil {
		t.Fatal("accepted wrong staging directory")
	}
}
