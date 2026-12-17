#requires -Version 5.1
[CmdletBinding(SupportsShouldProcess)]
param(
    [ValidateSet('Enable','Disable','Status')][string]$Action = 'Status',
    [ValidateSet('Chrome','Edge','Firefox','Yandex')][string[]]$Browsers = @('Chrome','Edge','Firefox'),
    [switch]$UseSystemDns
)

function Get-BrowserValues {
    param([string[]]$Selected, [bool]$IncludeDns)
    $paths = @{
        Chrome = 'SOFTWARE\Policies\Google\Chrome'
        Edge = 'SOFTWARE\Policies\Microsoft\Edge'
        Firefox = 'SOFTWARE\Policies\Mozilla\Firefox'
        Yandex = 'SOFTWARE\Policies\YandexBrowser'
    }
    foreach ($browser in 'Chrome','Edge','Firefox','Yandex') {
        if ($Selected -notcontains $browser) { continue }
        $path = $paths[$browser]
        if ($browser -eq 'Firefox') {
            [pscustomobject]@{ Browser=$browser; Path=$path; Name='DisableEncryptedClientHello'; Kind='DWord'; Value=1 }
            if ($IncludeDns) {
                [pscustomobject]@{ Browser=$browser; Path="$path\DNSOverHTTPS"; Name='Enabled'; Kind='DWord'; Value=0 }
                [pscustomobject]@{ Browser=$browser; Path="$path\DNSOverHTTPS"; Name='Locked'; Kind='DWord'; Value=1 }
            }
        } else {
            if ($browser -ne 'Yandex') {
                [pscustomobject]@{ Browser=$browser; Path=$path; Name='EncryptedClientHelloEnabled'; Kind='DWord'; Value=0 }
            }
            if ($IncludeDns) {
                [pscustomobject]@{ Browser=$browser; Path=$path; Name='DnsOverHttpsMode'; Kind='String'; Value='off' }
            }
        }
    }
}

function Read-PolicyValue($Root, $Path, $Name) {
    $key = $Root.OpenSubKey($Path)
    if (!$key) { return }
    try {
        if ($key.GetValueNames() -contains $Name) {
            [pscustomobject]@{
                Kind = $key.GetValueKind($Name).ToString()
                Value = $key.GetValue($Name, $null, 'DoNotExpandEnvironmentNames')
            }
        }
    } finally { $key.Dispose() }
}

function Add-PolicyValue($Root, $Path, $Name, $Kind, $Value) {
    $key = $Root.CreateSubKey($Path)
    try {
        if ($key.GetValueNames() -contains $Name) { throw "Policy changed during setup at $Path\$Name" }
        $key.SetValue($Name, $Value, $Kind)
    } finally { $key.Dispose() }
}

function Remove-PolicyValue($Root, $Path, $Name) {
    $key = $Root.OpenSubKey($Path, $true)
    if (!$key) { return }
    try { $key.DeleteValue($Name, $false) } finally { $key.Dispose() }
}

function Remove-EmptyPolicyKey($Root, $Path) {
    $key = $Root.OpenSubKey($Path)
    if (!$key) { return }
    try { $empty = !$key.ValueCount -and !$key.SubKeyCount } finally { $key.Dispose() }
    if ($empty) { $Root.DeleteSubKey($Path, $false) }
}

function Get-PolicyState($Root, $Policy) {
    $marker = "$($Policy.Browser).$($Policy.Name)"
    $owner = Read-PolicyValue $Root $ownershipPath $marker
    $current = Read-PolicyValue $Root $Policy.Path $Policy.Name
    $currentValue = $null
    if ($current) { $currentValue = $current.Value }
    $same = $current -and $current.Kind -eq $Policy.Kind -and $current.Value -ceq $Policy.Value
    $owned = $owner -and $owner.Kind -eq 'DWord' -and $owner.Value -in 1,2
    [pscustomobject]@{
        Browser = $Policy.Browser
        Policy = $Policy.Name
        Current = $currentValue
        Matches = $same
        Owned = $owned
    }
}

function Undo-BrowserValue($Root, $Policy) {
    $state = Get-PolicyState $Root $Policy
    if (!$state.Owned) { return }
    if ($state.Matches) {
        Remove-PolicyValue $Root $Policy.Path $Policy.Name
    } elseif ($null -ne $state.Current) {
        Write-Warning "Preserving changed policy $($Policy.Path)\$($Policy.Name)"
    }
    $marker = "$($Policy.Browser).$($Policy.Name)"
    $owner = Read-PolicyValue $Root $ownershipPath $marker
    if ($owner.Value -eq 2) { Remove-EmptyPolicyKey $Root $Policy.Path }
    Remove-PolicyValue $Root $ownershipPath $marker
}

function Invoke-BrowserPolicy($Root, $Operation, $Selected, [bool]$SystemDns) {
    if ($Operation -eq 'Enable' -and $Selected -contains 'Yandex' -and !$SystemDns) {
        throw 'Yandex Browser for organizations supports only the -UseSystemDns option here.'
    }
    $ownershipPath = 'SOFTWARE\BigBrother\BrowserNamePolicy'
    $policies = @(Get-BrowserValues $Selected ($Operation -ne 'Enable' -or $SystemDns))
    if ($Operation -eq 'Enable') {
        $missing = foreach ($policy in $policies) {
            $state = Get-PolicyState $Root $policy
            if ($state.Matches) { continue }
            if ($state.Owned -or $null -ne $state.Current) {
                throw "Policy conflict at $($policy.Path)\$($policy.Name). Review existing policy before enabling."
            }
            $policy
        }
        $added = @()
        try {
            foreach ($policy in $missing) {
                $marker = "$($policy.Browser).$($policy.Name)"
                $existing = $Root.OpenSubKey($policy.Path)
                # Marker 2 also owns the newly created key if it is empty on removal.
                $ownership = if ($existing) { $existing.Dispose(); 1 } else { 2 }
                Add-PolicyValue $Root $ownershipPath $marker DWord $ownership
                try {
                    Add-PolicyValue $Root $policy.Path $policy.Name $policy.Kind $policy.Value
                } catch {
                    Remove-PolicyValue $Root $ownershipPath $marker
                    if ($ownership -eq 2) { Remove-EmptyPolicyKey $Root $policy.Path }
                    throw
                }
                $added += $policy
            }
        } catch {
            [array]::Reverse($added)
            foreach ($policy in $added) {
                try { Undo-BrowserValue $Root $policy }
                catch { Write-Warning "Rollback incomplete. Retry Disable. $_" }
            }
            throw
        }
    } elseif ($Operation -eq 'Disable') {
        [array]::Reverse($policies)
        foreach ($policy in $policies) { Undo-BrowserValue $Root $policy }
        [array]::Reverse($policies)
    }
    foreach ($policy in $policies) { Get-PolicyState $Root $policy }
}

if ($MyInvocation.InvocationName -ne '.') {
    $ErrorActionPreference = 'Stop'
    if ($UseSystemDns -and $Action -ne 'Enable') { throw 'Use -UseSystemDns only when enabling.' }
    if ($Action -ne 'Enable' -and !$PSBoundParameters.ContainsKey('Browsers')) { $Browsers += 'Yandex' }
    if ($Action -ne 'Status') {
        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
        if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
            throw 'Run from an elevated PowerShell session.'
        }
        if (!$PSCmdlet.ShouldProcess(($Browsers -join ', '), "$Action machine-wide browser name policies")) { return }
    }
    $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey('LocalMachine', 'Registry64')
    try { Invoke-BrowserPolicy $root $Action $Browsers $UseSystemDns.IsPresent }
    finally { $root.Dispose() }
}
