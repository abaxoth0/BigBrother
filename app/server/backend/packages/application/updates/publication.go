package updates

import (
	"encoding/json"
	"errors"
	"regexp"
	"slices"
	"strconv"
	"strings"
)

const (
	legacyBridgeVersion    = "2.2.1"
	inventoryBridgeVersion = "3.0.1"
)

// Package is a published artifact and the optional format marker from its build manifest.
type Package struct {
	Manifest
	PublicationFormat int `json:"publication_format,omitempty"`
}

// Publication is stored as one setting so every request observes one release.
type Publication struct {
	Package
	BundleSource    string   `json:"bundle_source,omitempty"`
	LegacyBridge    *Package `json:"legacy_bridge,omitempty"`
	LegacySetup     *Package `json:"legacy_setup,omitempty"`
	InventoryBridge *Package `json:"inventory_bridge,omitempty"`
}

var bundleDirectory = regexp.MustCompile(`^BB-[0-9a-f]{24}$`)

func (p *Publication) validBundleSource() bool {
	source := p.BundleSource
	if (p.PublicationFormat != 2 && p.PublicationFormat != 3) || !strings.HasPrefix(source, `\\`) || len(source) > 2048 ||
		strings.ContainsAny(source, "\r\n\x00\":/*?<>|") || !strings.HasSuffix(strings.ToLower(source), ".bbupdate") {
		return false
	}
	parts := strings.Split(source[2:], `\`)
	if len(parts) < 3 {
		return false
	}
	for _, part := range parts {
		if part == "" || strings.HasSuffix(part, ".") || strings.HasSuffix(part, " ") {
			return false
		}
	}
	parent := source[:strings.LastIndexByte(source, '\\')+1]
	cache, _, ok := strings.Cut(strings.TrimPrefix(p.Location, parent), `\`)
	if !ok || !bundleDirectory.MatchString(cache) {
		return false
	}
	packages := []*Package{&p.Package}
	if p.PublicationFormat == 2 {
		packages = append(packages, p.LegacyBridge, p.LegacySetup, p.InventoryBridge)
	}
	for _, pkg := range packages {
		if pkg == nil || pkg.Location != parent+cache+`\`+pkg.File {
			return false
		}
	}
	return true
}

func ParsePublication(data string) (*Publication, error) {
	var p Publication
	if len(data) > 4*MaxMetadataSize || !json.Valid([]byte(data)) {
		return nil, errors.New("invalid update publication")
	}
	decoder := json.NewDecoder(strings.NewReader(data))
	decoder.DisallowUnknownFields()
	if err := decoder.Decode(&p); err != nil {
		return nil, err
	}
	if err := p.Manifest.Validate(); err != nil {
		return nil, err
	}
	if p.BundleSource != "" && !p.validBundleSource() {
		return nil, errors.New("invalid update bundle source or staging directory")
	}
	switch p.PublicationFormat {
	case 0:
		if len(data) >= MaxMetadataSize || p.LegacyBridge != nil || p.LegacySetup != nil || p.InventoryBridge != nil {
			return nil, errors.New("invalid single-package publication")
		}
		if strings.HasSuffix(strings.ToLower(p.File), "-client-setup.exe") ||
			strings.HasSuffix(strings.ToLower(p.Location), "-client-setup.exe") {
			return nil, errors.New("publish Client Setup as the setup companion of a release")
		}
	case 3:
		if p.BundleSource == "" || p.LegacyBridge != nil || p.LegacySetup != nil || p.InventoryBridge != nil ||
			p.File != "BigBrother-"+p.Version+"-Client-Update.exe" || p.Signature == "" {
			return nil, errors.New("invalid standalone client update")
		}
	case 2:
		if p.LegacyBridge == nil || p.LegacySetup == nil || p.InventoryBridge == nil {
			return nil, errors.New("release requires the legacy bridge, Client Setup and inventory bridge")
		}
		components := strings.Split(p.Version, ".")
		if len(components) != 3 {
			return nil, errors.New("release version must have three numeric components")
		}
		for _, component := range components {
			value, _ := strconv.Atoi(component)
			if value > 65534 || strconv.Itoa(value) != component {
				return nil, errors.New("invalid release version component")
			}
		}
		if versionCompare(p.Version, inventoryBridgeVersion) < 0 {
			return nil, errors.New("release predates the inventory bridge")
		}
		digests := make(map[string]string, 4)
		for _, part := range []struct {
			pkg           *Package
			version, kind string
		}{
			{&p.Package, p.Version, "Update"},
			{p.LegacyBridge, legacyBridgeVersion, "Update"},
			{p.LegacySetup, p.Version, "Setup"},
			{p.InventoryBridge, inventoryBridgeVersion, "Update"},
		} {
			if err := part.pkg.Manifest.Validate(); err != nil {
				return nil, err
			}
			name := "BigBrother-" + part.version + "-Client-" + part.kind + ".exe"
			base := part.pkg.Location[strings.LastIndexAny(part.pkg.Location, `\/`)+1:]
			if part.pkg.Version != part.version || !strings.EqualFold(part.pkg.File, name) || !strings.EqualFold(base, name) ||
				(part.pkg.PublicationFormat != 0 && part.pkg.PublicationFormat != 2) {
				return nil, errors.New("release requires a matching manifest for " + name)
			}
			if previous, ok := digests[part.pkg.SHA256]; ok && previous != name {
				return nil, errors.New(previous + " and " + name + " refer to the same package")
			}
			digests[part.pkg.SHA256] = name
		}
		if p.Version == inventoryBridgeVersion && (p.SHA256 != p.InventoryBridge.SHA256 || p.Size != p.InventoryBridge.Size) {
			return nil, errors.New("inventory bridge differs from the published release of the same version")
		}
	default:
		return nil, errors.New("unsupported update publication format")
	}
	return &p, nil
}

func versionCompare(left, right string) int {
	var versions [2][4]int
	for i, version := range []string{left, right} {
		for j, part := range strings.Split(version, ".") {
			versions[i][j], _ = strconv.Atoi(part)
		}
	}
	return slices.Compare(versions[0][:], versions[1][:])
}

// Select returns only the artifact that the authenticated client's updater understands.
func (p *Publication) Select(command string, processMonitor bool) *Manifest {
	switch command {
	case "GET_CLIENT_UPDATE_V2":
		return &p.Manifest
	case "GET_CLIENT_SETUP_UPDATE":
		if p.LegacySetup != nil {
			return &p.LegacySetup.Manifest
		}
		return nil
	case "GET_CLIENT_UPDATE", "GET_CLIENT_UPDATE_DETAILS":
	default:
		return nil
	}

	if p.PublicationFormat == 3 {
		return nil
	}
	if p.PublicationFormat == 2 {
		if processMonitor {
			return &p.InventoryBridge.Manifest
		}
		return &p.LegacyBridge.Manifest
	}
	// A previously saved single update has no bridge. Historic 3.0 updates
	// introduce the process monitor and will be rejected by a 2.x updater.
	if !processMonitor && versionCompare(p.Version, "3.0.0") >= 0 {
		return nil
	}
	if processMonitor && versionCompare(p.Version, inventoryBridgeVersion) > 0 {
		return nil
	}
	return &p.Manifest
}
