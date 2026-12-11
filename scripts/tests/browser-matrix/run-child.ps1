$ErrorActionPreference = 'Stop'
$dir = $PSScriptRoot
$spec = Get-Content "$dir\case.json" -Raw | ConvertFrom-Json
$out = Join-Path "$dir\output" $spec.tag
try {
    $principal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
    if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Expected a standard Windows user' }
    if ($env:USERNAME -notmatch '^BBWM[0-9a-f]{10}$') { throw 'Expected the disposable matrix account' }
    $ErrorActionPreference='Continue'
    & "$dir\node.exe" "$dir\browser.cjs" 2> "$out.stderr"
    $ec=$LASTEXITCODE
    Set-Content "$out.status" "$env:USERNAME standardUser=True exit=$ec"
    exit $ec
} catch {
    Add-Content "$out.stderr" "Setup error $($_.InvocationInfo.ScriptLineNumber) $($_.Exception.Message)"
    Set-Content "$out.status" 'exit=1'
    exit 1
}
