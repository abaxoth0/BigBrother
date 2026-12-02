#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ClientSetup,
    [Parameter(Mandatory)][string]$ServerSetup
)

$ErrorActionPreference = 'Stop'
$packages = @{ Client = (Resolve-Path $ClientSetup).Path; Server = (Resolve-Path $ServerSetup).Path }
$ruleIds = @('BigBrother.Server.Inbound.TCP', 'BigBrother.Server.Inbound.Discovery')
$survivorId = 'BigBrother.SetupTest.ScopedDiscovery'
$legacyNames = @('BigBrother Server (TCP 1984)', 'BigBrother Discovery (UDP 42069)')
if ((Get-Service 'BigBrother*' -ErrorAction SilentlyContinue) -or
    (Test-Path "$env:ProgramData\BigBrother") -or
    (Get-NetFirewallRule -DisplayName 'BigBrother*' -ErrorAction SilentlyContinue)) {
    throw 'Use a fresh disposable Windows VM with no BigBrother services, data, or rules.'
}

$root = Join-Path $env:ProgramFiles ("BigBrother-setup-test-" + [guid]::NewGuid())
function Run-Setup([string]$File, [string[]]$Arguments) {
    $result = Start-Process -FilePath $File -ArgumentList $Arguments -Wait -PassThru
    if ($result.ExitCode -ne 0) { throw "$File returned $($result.ExitCode)" }
}

function Assert-ServerRules {
    foreach ($id in $ruleIds) {
        $rule = Get-NetFirewallRule -PolicyStore PersistentStore -Name $id
        if ($rule.Direction -ne 'Inbound' -or $rule.Action -ne 'Allow') { throw "Wrong direction/action for $id" }
        $program = [Environment]::ExpandEnvironmentVariables(($rule | Get-NetFirewallApplicationFilter).Program)
        if ($program -ne "$root\Server\BigBrother Server Daemon.exe") { throw "Wrong program for $id" }
        $port = $rule | Get-NetFirewallPortFilter
        if ($rule.Profile -ne 'Any') { throw "Wrong default profile for $id" }
        if ($id -like '*.Discovery') {
            if ($port.Protocol -ne 'UDP' -or $port.LocalPort -ne '42069' -or
                'LocalSubnet' -notin ($rule | Get-NetFirewallAddressFilter).RemoteAddress) {
                throw 'Wrong discovery rule scope'
            }
        } elseif ($port.Protocol -ne 'TCP' -or $port.LocalPort -ne '1984') {
            throw 'Wrong TCP port.'
        }
    }
}

foreach ($first in 'Client', 'Server') {
    New-NetFirewallRule -Name $survivorId -DisplayName $legacyNames[1] -Direction Inbound -Action Allow -Protocol UDP -LocalPort 42069 -Profile Domain,Private -Program "$env:SystemRoot\System32\notepad.exe" | Out-Null
    $second = if ($first -eq 'Client') { 'Server' } else { 'Client' }
    foreach ($product in $first, $second) {
        if ($product -eq 'Client') {
            New-NetFirewallRule -DisplayName $legacyNames[0] -Direction Inbound -Action Allow -Protocol TCP -LocalPort 1984 -Profile Domain,Private | Out-Null
            New-NetFirewallRule -DisplayName $legacyNames[1] -Direction Inbound -Action Allow -Protocol UDP -LocalPort 42069 -Profile Domain,Private | Out-Null
        }
        Run-Setup $packages[$product] @('/SP-', '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART',
            '/TASKS=servicemanual', (('/DIR="{0}\{1}"') -f $root, $product))
        if ($product -eq 'Server') {
            Start-Service 'BigBrother Server'
            $deadline = (Get-Date).AddSeconds(30)
            while ((Get-Date) -lt $deadline -and
                -not (Get-NetFirewallRule -Name $ruleIds[1] -ErrorAction SilentlyContinue)) { Start-Sleep -Milliseconds 250 }
        } elseif (Get-NetFirewallRule -DisplayName $legacyNames -ErrorAction SilentlyContinue | Where-Object Name -ne $survivorId) {
            throw 'Legacy client ingress rules remain after Setup.'
        }
    }
    Assert-ServerRules
    Run-Setup $packages.Client @('/SP-', '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART',
        '/TASKS=servicemanual', (('/DIR="{0}\Client"') -f $root))
    Assert-ServerRules
    foreach ($product in 'Client', 'Server') {
        $uninstaller = Get-ChildItem "$root\$product\unins*.exe" | Select-Object -First 1
        Run-Setup $uninstaller.FullName @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART')
        if ($product -eq 'Client') { Assert-ServerRules }
    }
    if (Get-NetFirewallRule -Name $ruleIds -ErrorAction SilentlyContinue) { throw 'Server uninstall left rules installed.' }
    Get-NetFirewallRule -Name $survivorId | Remove-NetFirewallRule
}
Write-Output 'Both installation orders, legacy rule migration, and independent uninstall passed.'
