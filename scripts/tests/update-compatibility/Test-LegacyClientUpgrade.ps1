#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet("2.1.0", "2.1.1", "2.2.0")][string]$FromVersion,
    [Parameter(Mandatory)][string]$BridgeManifest,
    [Parameter(Mandatory)][string]$SetupManifest,
    [string]$Install = (Join-Path $env:ProgramFiles "BigBrother"),
    [int]$TimeoutMinutes = 15
)

$ErrorActionPreference = "Stop"
$staging = Join-Path $env:ProgramData "BigBrotherClientUpdates"
$gui = Join-Path $Install "GUI\BigBrother Client.exe"
$identityFile = Join-Path $Install "client_sigkey.key"

function Assert-Version([string]$Expected) {
    $binary = (Get-Item -LiteralPath $gui).VersionInfo.ProductVersion
    $marker = (Get-Content -Raw -LiteralPath (Join-Path $Install "client-version.txt")).Trim()
    if ($binary -ne $Expected -or $marker -ne $Expected) {
        throw "Expected client $Expected, found GUI $binary and version marker $marker."
    }
}

function Test-UpdateFromUI($Manifest) {
    $seen = @()
    if (Test-Path -LiteralPath $staging) {
        $seen = @(Get-ChildItem -LiteralPath $staging -Directory | ForEach-Object { $_.FullName })
    }
    Write-Host "In the client Updates tab, check for updates and approve version $($Manifest.version)."
    Start-Process -FilePath $gui
    $deadline = [DateTime]::UtcNow.AddMinutes($TimeoutMinutes)
    while ([DateTime]::UtcNow -lt $deadline) {
        if (Test-Path -LiteralPath $staging) {
            foreach ($dir in Get-ChildItem -LiteralPath $staging -Directory) {
                if ($dir.FullName -in $seen) { continue }
                $path = Join-Path $dir.FullName "transaction.json"
                if (-not (Test-Path -LiteralPath $path)) { continue }
                $transaction = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
                if ($transaction.Update.version -ne $Manifest.version -or $transaction.Update.sha256 -ne $Manifest.sha256) {
                    throw "Unexpected publication in $path. Verify the server's published release."
                }
                if ($transaction.Phase -in @("failed", "restoring", "restored")) {
                    throw "Update entered $($transaction.Phase). Inspect $path and its adjacent logs."
                }
                if ($transaction.Phase -eq "complete") {
                    Assert-Version $Manifest.version
                    if ((Get-FileHash -LiteralPath $identityFile).Hash -ne $identityHash) {
                        throw "The registered client identity changed during the upgrade."
                    }
                    Write-Host "PASS $($Manifest.version) installed with its original identity ($path)."
                    return
                }
            }
        }
        Start-Sleep -Milliseconds 500
    }
    throw "Timed out waiting for an approved, completed $($Manifest.version) transaction."
}

$bridge = Get-Content -LiteralPath $BridgeManifest -Raw | ConvertFrom-Json
$setup = Get-Content -LiteralPath $SetupManifest -Raw | ConvertFrom-Json
if ($bridge.version -ne "2.2.1" -or [version]$setup.version -le [version]$bridge.version) {
    throw "Expected the 2.2.1 bridge and a newer full Client Setup manifest."
}
Assert-Version $FromVersion
$identityHash = (Get-FileHash -LiteralPath $identityFile).Hash
if ((Get-Service -Name "BigBrother Firewall").Status -ne "Running") {
    throw "Start the installed client service and connect this test VM to the publishing server."
}
Test-UpdateFromUI $bridge
Test-UpdateFromUI $setup

if ((Get-Service -Name "BigBrother Client").Status -ne "Running") {
    throw "The migrated BigBrother Client backend is not running."
}
$monitor = (Get-Item -LiteralPath (Join-Path $Install "BigBrother Process Monitor.exe")).VersionInfo.ProductVersion
if ($monitor -ne $setup.version) { throw "The process monitor has version '$monitor'." }
Write-Host "PASS $FromVersion -> $($bridge.version) -> $($setup.version) using the installed updaters."
