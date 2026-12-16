#requires -Version 5.1
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot '../Set-BrowserNamePolicy.ps1')

class MemoryPolicyKey {
    [hashtable]$Values = @{}
    [int]$ValueCount
    [int]$SubKeyCount
    [string]$FailName

    [string[]] GetValueNames() { return $this.Values.Keys }
    [string] GetValueKind($name) { return $this.Values[$name].Kind }
    [object] GetValue($name, $default, $options) { return $this.Values[$name].Value }
    [void] SetValue($name, $value, $kind) {
        if ($name -eq $this.FailName) { throw "Injected failure for $name" }
        $this.Values[$name] = @{Kind=$kind; Value=$value}
        $this.ValueCount = $this.Values.Count
    }
    [void] DeleteValue($name, $ifMissing) {
        $this.Values.Remove($name)
        $this.ValueCount = $this.Values.Count
    }
    [void] Dispose() {}
}

class MemoryRegistry {
    [hashtable]$Keys = @{}
    [object] OpenSubKey($path) { return $this.Keys[$path] }
    [object] OpenSubKey($path, $write) { return $this.Keys[$path] }
    [object] CreateSubKey($path) {
        if (!$this.Keys.ContainsKey($path)) { $this.Keys[$path] = [MemoryPolicyKey]::new() }
        return $this.Keys[$path]
    }
    [void] DeleteSubKey($path, $ifMissing) { $this.Keys.Remove($path) }
}

function Assert-Policy($Condition, $Message) {
    if (!$Condition) { throw $Message }
}

function Test-BrowserPolicy($Registry) {
    $all = @('Chrome','Edge','Firefox')
    $chrome = 'SOFTWARE\Policies\Google\Chrome'
    $edge = 'SOFTWARE\Policies\Microsoft\Edge'
    $mozilla = 'SOFTWARE\Policies\Mozilla\Firefox'
    $ech = 'EncryptedClientHelloEnabled'
    $state = @(Invoke-BrowserPolicy $Registry Status $all $false)
    Assert-Policy ($state.Count -eq 7 -and !($state | Where-Object Matches)) 'Unexpected initial state'
    Assert-Policy (!$Registry.OpenSubKey($edge)) 'Status created a key'

    $state = @(Invoke-BrowserPolicy $Registry Enable $all $false)
    Assert-Policy ($state.Count -eq 3 -and !($state | Where-Object { !$_.Owned -or !$_.Matches })) 'ECH enable'
    Assert-Policy (!(Read-PolicyValue $Registry $edge DnsOverHttpsMode)) 'DoH enabled by default'
    $state = @(Invoke-BrowserPolicy $Registry Enable $all $true)
    Assert-Policy ($state.Count -eq 7 -and !($state | Where-Object { !$_.Owned -or !$_.Matches })) 'Enable DoH policies'
    Assert-Policy ((Read-PolicyValue $Registry $chrome $ech).Value -eq 0) 'Chrome ECH'
    Assert-Policy ((Read-PolicyValue $Registry $edge DnsOverHttpsMode).Value -ceq 'off') 'Edge DoH'
    Assert-Policy ((Read-PolicyValue $Registry $mozilla DisableEncryptedClientHello).Value -eq 1) 'Firefox ECH'
    Assert-Policy ((Read-PolicyValue $Registry "$mozilla\DNSOverHTTPS" Enabled).Value -eq 0) 'Firefox DoH'
    Assert-Policy ((Read-PolicyValue $Registry "$mozilla\DNSOverHTTPS" Locked).Value -eq 1) 'Firefox lock'
    $null = Invoke-BrowserPolicy $Registry Enable $all $true
    $null = Invoke-BrowserPolicy $Registry Disable Chrome $false
    Assert-Policy (!$Registry.OpenSubKey($chrome)) 'Chrome key remained'
    Assert-Policy ($Registry.OpenSubKey($edge)) 'Unselected browser removed'
    $null = Invoke-BrowserPolicy $Registry Disable $all $false
    $null = Invoke-BrowserPolicy $Registry Disable $all $false
    Assert-Policy (!$Registry.OpenSubKey($mozilla)) 'Firefox policy key remained'

    $state = @(Invoke-BrowserPolicy $Registry Enable Yandex $true)
    Assert-Policy ($state.Count -eq 1 -and $state[0].Policy -eq 'DnsOverHttpsMode') 'Yandex must only set DoH'
    $null = Invoke-BrowserPolicy $Registry Disable Yandex $false
    Assert-Policy (!$Registry.OpenSubKey('SOFTWARE\Policies\YandexBrowser')) 'Yandex cleanup'

    Add-PolicyValue $Registry $edge $ech DWord 0
    Add-PolicyValue $Registry $edge DnsOverHttpsMode String 'secure'
    $caught = $false
    try { $null = Invoke-BrowserPolicy $Registry Enable $all $true }
    catch { $caught = $_.Exception.Message -like '*Policy conflict*' }
    Assert-Policy $caught 'Conflicting enterprise setting accepted'
    Assert-Policy (!$Registry.OpenSubKey($chrome)) 'Partial changes on conflict'
    Assert-Policy ((Read-PolicyValue $Registry $edge DnsOverHttpsMode).Value -ceq 'secure') 'Existing DoH changed'

    $null = Invoke-BrowserPolicy $Registry Enable $all $false
    Remove-PolicyValue $Registry $chrome $ech
    Add-PolicyValue $Registry $chrome $ech String '0'
    $null = Invoke-BrowserPolicy $Registry Disable $all $false
    Assert-Policy ((Read-PolicyValue $Registry $chrome $ech).Kind -eq 'String') 'Changed policy deleted'
    Assert-Policy ((Read-PolicyValue $Registry $edge $ech).Kind -eq 'DWord') 'Matching foreign policy claimed'
}

Test-BrowserPolicy ([MemoryRegistry]::new())
$fake = [MemoryRegistry]::new()
$fake.CreateSubKey('SOFTWARE\Policies\Microsoft\Edge').FailName = 'DnsOverHttpsMode'
$failed = $false
try { $null = Invoke-BrowserPolicy $fake Enable Chrome,Edge $true }
catch { $failed = $_.Exception.Message -like '*Injected failure*' }
Assert-Policy $failed 'Injected failure missed'
$after = Invoke-BrowserPolicy $fake Status Chrome,Edge $false
Assert-Policy (!($after | Where-Object { $_.Owned -or $_.Matches })) 'Rollback incomplete'
Assert-Policy (!$fake.OpenSubKey('SOFTWARE\Policies\Google\Chrome')) 'Rollback left a new key'
Assert-Policy ($fake.OpenSubKey('SOFTWARE\Policies\Microsoft\Edge')) 'Rollback deleted an existing key'

if ([Environment]::OSVersion.Platform -eq [PlatformID]::Win32NT) {
    $name = 'SOFTWARE\BigBrother-PolicyTest-' + [guid]::NewGuid().ToString('N')
    $hive = [Microsoft.Win32.Registry]::CurrentUser
    $testRoot = $hive.CreateSubKey($name)
    try { Test-BrowserPolicy $testRoot }
    finally {
        $testRoot.Dispose()
        $hive.DeleteSubKeyTree($name)
    }
    Write-Output 'Temporary HKCU policy checks passed.'
}
Write-Output 'Browser name policy tests passed.'
