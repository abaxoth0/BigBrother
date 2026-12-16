# Query the isolated fixture directly without changing Windows network settings.
param(
    [Parameter(Mandatory)][ValidateSet('baseline','filtered')][string]$Phase,
    [Parameter(Mandatory)][ipaddress]$Resolver,
    [Parameter(Mandatory)][ipaddress]$Origin
)
$ErrorActionPreference = 'Stop'
$type = if ($Origin.AddressFamily -eq 'InterNetworkV6') { 'AAAA' } else { 'A' }
$failures = @()
foreach ($name in 'allow.bbqual.test', 'deny.bbqual.test', 'unlisted.test') {
    foreach ($tcp in $false, $true) {
        $expected = $Origin.ToString()
        if ($Phase -eq 'filtered' -and $name -ne 'allow.bbqual.test') {
            $expected = if ($tcp) { 'ERROR_TIMEOUT', 'NO_PACKET' } else { 'RCODE_REFUSED' }
        }
        try {
            $answers = @(Resolve-DnsName "$name." -Server $Resolver.ToString() -Type $type -DnsOnly -NoHostsFile -TcpOnly:$tcp -QuickTimeout |
                Where-Object { $_.IPAddress } | ForEach-Object { ([ipaddress]$_.IPAddress).ToString() })
            $actual = $answers -join ','
        } catch {
            $actual = $_.FullyQualifiedErrorId.Split(',')[0]
        }
        if ($actual -notin $expected) {
            $failures += "$type $name TCP=$tcp expected $($expected -join ' or '), received $actual"
        }
        [pscustomobject]@{
            Phase = $Phase
            Name = $name
            Type = $type
            TCP = $tcp
            Expected = $expected -join ' or '
            Actual = $actual
        }
    }
}
if ($failures) { throw "Unexpected DNS results for $Phase with resolver $Resolver. $($failures -join '. ')" }
