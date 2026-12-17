param(
    [Parameter(Mandatory)][string]$Stage,
    [ValidateSet('edge','chrome','yandex','opera','firefox','curl')][string[]]$Browsers = @('edge','chrome','yandex','opera','firefox'),
    [ValidateSet('https','http','clear-sni','reuse','ech-policy','h3')][string[]]$Modes = @('https','http'),
    [Parameter(Mandatory)][ValidateSet('baseline','filtered')][string]$Phase,
    [ipaddress]$EchFixture,
    [string]$OperaPath = (Join-Path $env:LOCALAPPDATA 'Programs\Opera\opera.exe')
)
$ErrorActionPreference = 'Stop'
if ($Modes -contains 'ech-policy' -and (!$EchFixture -or $EchFixture.AddressFamily -ne 'InterNetwork')) {
    throw 'Specify the private ECH fixture IPv4 address with -EchFixture.'
}
$Stage = (Resolve-Path $Stage).Path
$run = [guid]::NewGuid().ToString('N').Substring(0,10)
$name = "BBWM$run"
$dir = Join-Path $env:ProgramData "BB-WebMatrix-$run"
$result = New-Item -ItemType Directory (Join-Path $Stage "result-$run")
$user = $null
function Note($value) { Add-Content (Join-Path $result 'session.txt') "$(Get-Date -Format o) $value" }
try {
    foreach ($f in 'runtime.zip','browser.cjs','run-child.ps1','spki.txt','cert9.db','ServerCertificate') {
        if (-not (Test-Path (Join-Path $Stage $f) -PathType Leaf)) { throw "Missing $f" }
    }
    $password = ConvertTo-SecureString (([guid]::NewGuid().ToString('N'))+'%v4R') -AsPlainText -Force
    $user = New-LocalUser $name -Password $password
    $group = Get-LocalGroup -SID S-1-5-32-545
    if (-not (Get-LocalGroupMember $group | Where-Object SID -eq $user.SID)) { Add-LocalGroupMember $group $user }
    $cred = [PSCredential]::new("$env:COMPUTERNAME\$name",$password)
    New-Item -ItemType Directory $dir | Out-Null
    icacls $dir /inheritance:r /grant:r '*S-1-5-18:(OI)(CI)F' '*S-1-5-32-544:(OI)(CI)F' "*$($user.SID):(OI)(CI)RX" | Out-Null
    if ($LASTEXITCODE) { throw 'Fixture permissions' }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::ExtractToDirectory((Join-Path $Stage 'runtime.zip'),$dir)
    foreach ($f in 'browser.cjs','run-child.ps1','cert9.db','spki.txt','ServerCertificate') {
        Copy-Item (Join-Path $Stage $f) $dir -Recurse
    }
    if ($Browsers -contains 'curl') { Copy-Item (Join-Path $Stage 'ca.pem') $dir }
    if ($Browsers -contains 'firefox') { Copy-Item (Join-Path $Stage 'geckodriver.exe') $dir }
    $output = New-Item -ItemType Directory (Join-Path $dir 'output')
    icacls $output.FullName /grant "*$($user.SID):(OI)(CI)M" | Out-Null
    if ($LASTEXITCODE) { throw 'Output permissions' }

    $files = @{
        curl = "$env:SystemRoot\System32\curl.exe"
        edge = "${env:ProgramFiles(x86)}\Microsoft\Edge\Application\msedge.exe"
        chrome = "$env:ProgramFiles\Google\Chrome\Application\chrome.exe"
        firefox = "$env:ProgramFiles\Mozilla Firefox\firefox.exe"
        yandex = "$env:ProgramFiles\Yandex\YandexBrowser\Application\browser.exe"
        opera = $OperaPath
    }
    if ($Browsers -contains 'opera' -and (Test-Path -LiteralPath $OperaPath) -and $OperaPath.StartsWith((Join-Path $env:SystemDrive Users) + '\',[StringComparison]::OrdinalIgnoreCase)) {
        # The disposable user cannot enter the installing user's profile. Copy the application only.
        $source = Split-Path -Parent $OperaPath
        $copy = Join-Path $dir 'opera'
        Copy-Item $source $copy -Recurse
        $installed = Get-ChildItem $source -Filter opera.exe -Recurse
        foreach ($file in $installed) {
            $destination = Join-Path $copy $file.FullName.Substring($source.Length+1)
            if ((Get-FileHash $file.FullName).Hash -ne (Get-FileHash $destination).Hash) { throw 'Opera copy verification failed' }
        }
        $files.opera = Join-Path $copy 'opera.exe'
        Note "Opera per-user program copy verified from $source"
    }
    Note "PHASE $Phase"
    foreach ($browser in $Browsers) {
        $exe = $files[$browser]
        if (-not (Test-Path -LiteralPath $exe -PathType Leaf)) { Note "MISSING $browser $exe"; continue }
        $version = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion
        foreach ($mode in $Modes) {
            if ($browser -eq 'curl' -and $mode -notin 'http','https') { continue }
            $tag = "$run-$browser-$mode"
            $spec = @{tag=$tag; browser=$browser; mode=$mode; phase=$Phase; exe=$exe; version=$version}
            if ($mode -eq 'ech-policy') { $spec.resolver = $EchFixture.IPAddressToString }
            $spec | ConvertTo-Json | Set-Content (Join-Path $dir 'case.json') -Encoding UTF8
            Note "START $tag $version"
            $p = Start-Process powershell.exe -Credential $cred -LoadUserProfile -WorkingDirectory $dir -PassThru -ArgumentList "-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File `"$dir\run-child.ps1`""
            if (-not $p.WaitForExit(160000)) { Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue; Note "TIMEOUT $tag" }
            foreach ($suffix in '.jsonl','.status','.stderr','-driver.log') {
                $file = Join-Path $output.FullName ($tag+$suffix)
                if (Test-Path $file) { Copy-Item $file $result.FullName }
            }
            Note "END $tag"
        }
    }
} catch {
    Note "ERROR $($_.InvocationInfo.ScriptLineNumber) $($_.Exception.Message)"
    throw
} finally {
    if ($user) {
        foreach ($process in Get-CimInstance Win32_Process) {
            try {
                if ((Invoke-CimMethod $process -MethodName GetOwnerSid -ErrorAction Stop).Sid -eq $user.SID.Value) {
                    Stop-Process -Id $process.ProcessId -Force -ErrorAction SilentlyContinue
                }
            } catch {}
        }
        for ($attempt=0; $attempt -lt 10; $attempt++) {
            $profile = Get-CimInstance Win32_UserProfile | Where-Object SID -eq $user.SID.Value
            if (-not $profile -or -not $profile.Loaded) { break }
            Start-Sleep -Seconds 1
        }
        try {
            if ($profile -and -not $profile.Loaded) { $profile | Remove-CimInstance }
        } finally {
            Remove-LocalUser -SID $user.SID
        }
    }
    for ($attempt=0; $attempt -lt 8 -and (Test-Path $dir); $attempt++) {
        try { Remove-Item -LiteralPath $dir -Recurse -Force -ErrorAction Stop }
        catch { Start-Sleep -Seconds 1 }
    }
    $profileLeft = $user -and (Get-CimInstance Win32_UserProfile | Where-Object SID -eq $user.SID.Value)
    Note "CLEAN user=$([bool](Get-LocalUser $name -ErrorAction SilentlyContinue)) directory=$(Test-Path $dir) profile=$([bool]$profileLeft)"
}
