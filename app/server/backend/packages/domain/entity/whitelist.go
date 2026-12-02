package entity

type WhitelistEntry struct {
	ID          string
	WhitelistID string `json:"-"`
	Value       string
	Sources     []string `json:"sources,omitempty"`
}

type Whitelist struct {
	ID        string
	Name      string
	ParentID  string
	IsActive  bool
	Temporary *WhitelistTimer `json:"temporary,omitempty"`
}

type WhitelistSnapshot struct {
	Lists         []*Whitelist
	EntriesByList map[string][]*WhitelistEntry
}

// Entries returns local entries followed by those inherited from the direct parent.
func (s *WhitelistSnapshot) Entries(wl *Whitelist) []*WhitelistEntry {
	own := s.EntriesByList[wl.ID]
	if wl.ParentID == "" || wl.ParentID == wl.ID {
		return own
	}
	return append(own[:len(own):len(own)], s.EntriesByList[wl.ParentID]...)
}

type WhitelistDetails struct {
	*Whitelist
	EntryCount int `json:"entryCount"`
}

type WhitelistPreset struct {
	Name             string   `json:"name"`
	ActiveWhitelists []string `json:"activeWhitelists"`
}

type WhitelistConflict struct {
	Pattern          string   `json:"pattern"`
	AllowedBy        []string `json:"allowedBy"`
	ExcludedBy       []string `json:"excludedBy"`
	AllowedPriority  int      `json:"allowedPriority,omitempty"`
	ExcludedPriority int      `json:"excludedPriority,omitempty"`
}

type WhitelistComposition struct {
	Entries   []*WhitelistEntry   `json:"entries"`
	Conflicts []WhitelistConflict `json:"conflicts"`
}

type WhitelistTimer struct {
	DurationSeconds  int64   `json:"durationSeconds"`
	RemainingSeconds float64 `json:"remainingSeconds"`
	AutoDelete       bool    `json:"autoDelete"`
}
