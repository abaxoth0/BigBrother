#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$TestExecutable
)

$ErrorActionPreference = 'Stop'
$service = 'BigBrother Server'
$group = Get-LocalGroup -Name 'BigBrother Operators'
if ((Get-Service -Name $service).Status -ne 'Stopped') {
    throw 'Use a disposable Windows test server with its backend stopped.'
}
$exe = (Get-CimInstance Win32_Service -Filter "Name='$service'").PathName.Trim('"')
$gui = Join-Path (Split-Path $exe) 'GUI\BigBrother Server.exe'
$settings = 'HKLM:\SOFTWARE\BigBrother\Updates'
$previous = (Get-ItemProperty -LiteralPath $settings -ErrorAction SilentlyContinue).VerifyServerPublication
$root = Join-Path $env:ProgramData ('BB-Operators-' + [guid]::NewGuid().ToString('N'))
$users = @()
try {
    New-Item -Type Directory $root | Out-Null
    icacls $root /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-32-545:(OI)(CI)RX' | Out-Null
    if ($LASTEXITCODE) { throw 'Test directory permissions failed' }
    Copy-Item -LiteralPath $TestExecutable -Destination "$root\check.exe"
    @'
param([string]$Role, [string]$Service, [string]$Gui)
$ErrorActionPreference = 'Stop'
$report = "$PSScriptRoot\$Role\result.txt"
try {
    $key = [Microsoft.Win32.Registry]::LocalMachine.OpenSubKey('SOFTWARE\BigBrother\Server')
    try {
        $sid = [Security.Principal.SecurityIdentifier]::new($key.GetValue('OperatorsSID'))
        $principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
        if ($principal.IsInRole($sid) -ne ($Role -eq 'operator')) { throw 'Incorrect group membership' }
    } finally { $key.Close() }
    if ($Role -eq 'operator') {
        Start-Service $Service
        Restart-Service $Service
    } else {
        sc.exe stop $Service | Out-Null
        if ($LASTEXITCODE -ne 5) { throw "Unexpected service control result $LASTEXITCODE" }
    }
    $check = Start-Process "$PSScriptRoot\check.exe" -ArgumentList "--check-access $Role $report" -Wait -PassThru
    if ($check.ExitCode -ne 0) { exit 1 }
    if ((Get-Content -LiteralPath $report -Raw) -ne 'PASS') { throw 'Access checks failed' }
    Remove-Item -LiteralPath $report
    if ($Role -eq 'operator') {
        $window = Start-Process $Gui -PassThru
        try {
            if (!$window.WaitForInputIdle(15000)) { throw 'Frontend did not start' }
            Start-Sleep -Seconds 3
            $window.Refresh()
            if ($window.HasExited -or !$window.MainWindowHandle -or $window.MainWindowTitle -notmatch '^BigBrother \p{L}+$') {
                throw 'No server management window'
            }
        } finally {
            if (!$window.HasExited) {
                $window.CloseMainWindow() | Out-Null
                if (!$window.WaitForExit(3000)) { $window.Kill() }
            }
        }
    }
    [IO.File]::WriteAllText($report, 'PASS')
} catch {
    $_.Exception.ToString() | Set-Content -LiteralPath $report
    exit 1
}
'@ | Set-Content "$root\run.ps1" -Encoding UTF8

    foreach ($role in 'operator','outsider') {
        $name = 'BBQA' + [guid]::NewGuid().ToString('N').Substring(0,12)
        $password = ConvertTo-SecureString ([guid]::NewGuid().ToString('N') + '!z8A') -AsPlainText -Force
        $user = New-LocalUser -Name $name -Password $password
        $users += $user
        $standard = Get-LocalGroup -SID S-1-5-32-545
        if (!(Get-LocalGroupMember $standard | Where-Object SID -eq $user.SID)) {
            Add-LocalGroupMember $standard $user
        }
        if ($role -eq 'operator') {
            & $exe --add-operator "$env:COMPUTERNAME\$name"
            if ($LASTEXITCODE) { throw 'Operator enrollment failed' }
        }
        New-Item -ItemType Directory "$root\$role" | Out-Null
        icacls "$root\$role" /grant "*$($user.SID):(OI)(CI)M" | Out-Null
        if ($LASTEXITCODE) { throw 'Output permissions failed' }
        $credential = [PSCredential]::new("$env:COMPUTERNAME\$name", $password)
        $arguments = '-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "{0}\run.ps1" {1} "{2}" "{3}"' -f $root,$role,$service,$gui
        $child = Start-Process powershell.exe -Credential $credential -LoadUserProfile -WorkingDirectory $root -PassThru -ArgumentList $arguments
        if (!$child.WaitForExit(90000)) { $child.Kill(); throw "$role test timed out" }
        $result = Get-Content "$root\$role\result.txt" -Raw
        if ($child.ExitCode -or $result -ne 'PASS') { throw "$role failed with $($child.ExitCode). $result" }
        Write-Output "PASS $role"
    }
} finally {
    Stop-Service $service -ErrorAction Continue
    if ($null -eq $previous) {
        Remove-ItemProperty $settings VerifyServerPublication -ErrorAction SilentlyContinue
    } else {
        Set-ItemProperty $settings VerifyServerPublication $previous
    }
    foreach ($user in $users) {
        Remove-LocalUser -SID $user.SID -ErrorAction Continue
        Get-CimInstance Win32_UserProfile -Filter "SID='$($user.SID)'" | Where-Object { !$_.Loaded } | Remove-CimInstance -ErrorAction Continue
    }
    if (Test-Path $root) { Remove-Item $root -Recurse -Force }
}
