package whitelistapplication

import (
	"fmt"
	"strings"

	"bigbrother_server_backend/packages/application/rules"
	"bigbrother_server_backend/packages/domain/entity"
)

func NormalizePriorities(entries []*entity.WhitelistEntry) ([]*entity.WhitelistEntry, error) {
	sources := map[string]*rules.Source{}
	result := make([]*entity.WhitelistEntry, 0, len(entries))
	for i, entry := range entries {
		source := sources[entry.WhitelistID]
		if source == nil {
			source = &rules.Source{}
			sources[entry.WhitelistID] = source
		}
		priority, body, err := source.Next(entry.Value)
		if err != nil {
			return nil, fmt.Errorf("line %d: %w", i+1, err)
		}
		if body == "" {
			continue
		}
		if strings.ContainsAny(body, "[]") || strings.Count(body, ":") > 1 {
			var ok bool
			body, ok = normalizeIPv6Rule(body)
			if !ok {
				return nil, fmt.Errorf("line %d: invalid priority or IPv6 rule, expected [2001:db8::1] with optional port selector", i+1)
			}
		}
		normalized := *entry
		normalized.Value = rules.FormatPriority(priority, body)
		result = append(result, &normalized)
	}
	return result, nil
}
