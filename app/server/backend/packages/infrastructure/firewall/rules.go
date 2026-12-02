package firewall

import (
	"fmt"
	"strings"
)

const TCPRule = "BigBrother Server (TCP)"
const DiscoveryRule = "BigBrother Server Discovery (UDP)"
const LegacyDiscoveryRule = "BigBrother Discovery (UDP 42069)"
const LegacyTCPRule = "BigBrother Server (TCP 1984)"

func syncRules(program string, tcpPort, discoveryPort int, publicEnabled bool, run func(string) error) error {
	if program == "" || tcpPort < 1 || tcpPort > 65535 || discoveryPort < 1 || discoveryPort > 65535 {
		return fmt.Errorf("invalid firewall program or port")
	}
	// PowerShell single-quoted literals escape quotes by doubling them.
	program = strings.ReplaceAll(program, "'", "''")
	profiles := "Private,Domain"
	if publicEnabled {
		profiles = "Any"
	}
	script := fmt.Sprintf(`$ErrorActionPreference = 'Stop'
try {
 $names = @('%s', '%s', '%s', '%s')
 Get-NetFirewallRule -PolicyStore PersistentStore | Where-Object {
   $_.Name -in @('BigBrother.Server.Inbound.TCP', 'BigBrother.Server.Inbound.Discovery') -or
   ($_.Direction -eq 'Inbound' -and $_.Action -eq 'Allow' -and $_.DisplayName -in $names -and
    [Environment]::ExpandEnvironmentVariables(($_ | Get-NetFirewallApplicationFilter).Program) -eq '%s')
 } | Remove-NetFirewallRule
 New-NetFirewallRule -PolicyStore PersistentStore -Name 'BigBrother.Server.Inbound.TCP' -DisplayName '%s' -Direction Inbound -Action Allow -Enabled True -Profile %s -Program '%s' -Protocol TCP -LocalPort %d | Out-Null
 New-NetFirewallRule -PolicyStore PersistentStore -Name 'BigBrother.Server.Inbound.Discovery' -DisplayName '%s' -Direction Inbound -Action Allow -Enabled True -Profile %s -Program '%s' -Protocol UDP -LocalPort %d -RemoteAddress LocalSubnet | Out-Null
} catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }
`, TCPRule, LegacyTCPRule, DiscoveryRule, LegacyDiscoveryRule, program, TCPRule, profiles, program, tcpPort, DiscoveryRule, profiles, program, discoveryPort)
	if err := run(script); err != nil {
		return fmt.Errorf("synchronize Windows Firewall rules: %w", err)
	}
	return nil
}
