# Exercise the checker without contacting a resolver or changing the adapter.
$ErrorActionPreference = 'Stop'

function Resolve-DnsName {
    [CmdletBinding()]
    param(
        [string]$Name, [string]$Server, [string]$Type,
        [switch]$DnsOnly, [switch]$NoHostsFile, [switch]$TcpOnly, [switch]$QuickTimeout
    )

    if ($Type -ne $expectedType) { throw "Unexpected query type $Type" }
    if ($Name -eq 'allow.bbqual.test.' -or $scenario -eq 'baseline' -or
        ($scenario -eq 'unexpected' -and $Name -eq 'unlisted.test.' -and $TcpOnly)) {
        return [pscustomobject]@{ IPAddress = $Server }
    }

    $id = if (!$TcpOnly) { 'RCODE_REFUSED' } elseif ($Name -eq 'unlisted.test.') { 'NO_PACKET' } else { 'ERROR_TIMEOUT' }
    Write-Error -ErrorId $id -Message $id -ErrorAction Stop
}

foreach ($address in 'fd42:bb:16::10', '192.168.122.1') {
    $expectedType = if ($address.Contains(':')) { 'AAAA' } else { 'A' }
    foreach ($scenario in 'baseline', 'filtered', 'unexpected', 'missing') {
        $phase = if ($scenario -in 'baseline', 'missing') { 'baseline' } else { 'filtered' }
        $failure = ''
        try {
            $results = @(& "$PSScriptRoot\test-dns.ps1" -Phase $phase -Resolver $address -Origin $address)
        } catch {
            $failure = $_.Exception.Message
        }
        if ($scenario -eq 'unexpected') {
            if (!$failure.Contains("unlisted.test TCP=True expected ERROR_TIMEOUT or NO_PACKET, received $address")) {
                throw "The checker missed an unlisted answer. $failure"
            }
        } elseif ($scenario -eq 'missing') {
            if (!$failure.Contains("unlisted.test TCP=True expected $address, received NO_PACKET")) {
                throw "The checker missed an absent control. $failure"
            }
        } elseif ($failure -or $results.Count -ne 6) {
            throw "Unexpected $scenario result for $address. $failure"
        }
    }
}
'IPv4 and IPv6 DNS checker tests passed.'
