param(
    [Parameter(Mandatory)][ValidateSet('Add','Remove')][string]$Action,
    [Parameter(Mandatory)][ipaddress]$Address
)
$ErrorActionPreference = 'Stop'
if ($Address.AddressFamily -ne 'InterNetwork') { throw 'Expected an IPv4 fixture address' }
$path = Join-Path $env:windir 'System32\drivers\etc\hosts'
$block = "`r`n$Address allow.bbqual.test deny.bbqual.test # BigBrother direct browser qualification`r`n"
# Round-trip all pre-existing bytes, including comments in the system code page.
$encoding = [Text.Encoding]::GetEncoding(28591)
$stream = [IO.File]::Open($path, 'Open', 'ReadWrite', 'Read')
try {
    $data = New-Object byte[] ([int]$stream.Length)
    if ($stream.Read($data,0,$data.Length) -ne $data.Length) { throw 'Could not read hosts file' }
    $original = $encoding.GetString($data)
    if ($Action -eq 'Remove') {
        $updated = $original.Replace($block,'')
    } elseif ($original.Contains($block)) {
        return
    } else {
        if ($original -match '(?im)^[^#\r\n]*\b(allow|deny)\.bbqual\.test\b') { throw 'Fixture names already exist in hosts' }
        $updated = $original + $block
    }
    if ($updated -ne $original) {
        $bytes = $encoding.GetBytes($updated)
        $stream.Position = 0
        $stream.Write($bytes,0,$bytes.Length)
        $stream.SetLength($bytes.Length)
        $stream.Flush()
    }
} finally { $stream.Dispose() }
