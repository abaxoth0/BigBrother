package whitelistapplication

import (
	"net/netip"
	"regexp"
	"strconv"
	"strings"

	"bigbrother_server_backend/packages/application/rules"
	"bigbrother_server_backend/packages/domain/entity"
)

var (
	domainLabel   = regexp.MustCompile(`^[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?$`)
	quotedPattern = regexp.MustCompile(`^"[a-zA-Z0-9.*_-]+"$`)
)

// Details counts the same parsed rule lines as the editor, including duplicates.
func Details(snapshot *entity.WhitelistSnapshot) []entity.WhitelistDetails {
	counts := make(map[string]int, len(snapshot.Lists))
	for id, entries := range snapshot.EntriesByList {
		for _, entry := range entries {
			_, body, _, err := rules.ReadPriority(entry.Value)
			if err == nil && validRuleBody(body) {
				counts[id]++
			}
		}
	}
	result := make([]entity.WhitelistDetails, 0, len(snapshot.Lists))
	for _, list := range snapshot.Lists {
		count := counts[list.ID]
		if list.ParentID != list.ID {
			count += counts[list.ParentID]
		}
		result = append(result, entity.WhitelistDetails{Whitelist: list, EntryCount: count})
	}
	return result
}

func normalizeIPv6Rule(body string) (string, bool) {
	host, excluded := strings.CutPrefix(body, "!")
	literal, suffix, found := strings.Cut(host, "]")
	if !found || !strings.HasPrefix(literal, "[") {
		return "", false
	}
	addr, err := netip.ParseAddr(literal[1:])
	if err != nil || !addr.Is6() || addr.Is4In6() || addr.Zone() != "" {
		return "", false
	}
	if suffix != "" && (!strings.HasPrefix(suffix, ":") || !validPortSelector(suffix[1:])) {
		return "", false
	}
	rule := "[" + addr.String() + "]" + suffix
	if excluded {
		rule = "!" + rule
	}
	return rule, true
}

func validRuleBody(body string) bool {
	if strings.HasPrefix(strings.TrimPrefix(body, "!"), "[") {
		_, ok := normalizeIPv6Rule(body)
		return ok
	}
	host, ports, hasPorts := strings.Cut(strings.TrimPrefix(body, "!"), ":")
	if len(host) == 0 || len(host) > 255 || (hasPorts && !validPortSelector(ports)) {
		return false
	}
	if ip, err := netip.ParseAddr(host); err == nil && ip.Is4() {
		return true
	}
	if quotedPattern.MatchString(host) {
		return true
	}
	host = strings.TrimPrefix(host, "*.")
	if len(host) > 253 || strings.Trim(host, "0123456789.") == "" {
		return false
	}
	for _, label := range strings.Split(host, ".") {
		if !domainLabel.MatchString(label) {
			return false
		}
	}
	return true
}

func validPortSelector(selector string) bool {
	if strings.HasPrefix(selector, "{") {
		if !strings.HasSuffix(selector, "}") {
			return false
		}
		selector = selector[1 : len(selector)-1]
	}
	for _, item := range strings.Split(selector, "|") {
		first, last, ranged := strings.Cut(item, "-")
		from, err := strconv.ParseUint(first, 10, 16)
		if err != nil {
			return false
		}
		if ranged {
			to, err := strconv.ParseUint(last, 10, 16)
			if err != nil || from > to {
				return false
			}
		}
	}
	return true
}
