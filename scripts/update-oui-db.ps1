# =============================================================================
# update-oui-db.ps1 — rebuild src/Ipam/Resources/oui.csv.gz from the live IEEE
# OUI registries. Run from the repo root:
#   pwsh scripts/update-oui-db.ps1
#
# Merges all three IEEE registries so longest-prefix match works:
#   MA-L (24-bit, /oui/oui.csv)   MA-M (28-bit, /oui28/mam.csv)   MA-S (36-bit, /oui36/oui36.csv)
# Output format: <hex prefix, 6-9 chars><TAB><vendor name>, one per line, gzipped.
# =============================================================================
$ErrorActionPreference = 'Stop'
$base = 'https://standards-oui.ieee.org'
$urls = @{
    'MA-L' = "$base/oui/oui.csv"
    'MA-M' = "$base/oui28/mam.csv"
    'MA-S' = "$base/oui36/oui36.csv"
}

$tmp = Join-Path ([IO.Path]::GetTempPath()) "oui-dl-$PID"
New-Item -ItemType Directory -Force $tmp | Out-Null

$map = @{}
foreach ($reg in $urls.Keys) {
    $p = Join-Path $tmp "$reg.csv"
    Write-Host "Downloading $reg from $($urls[$reg]) ..."
    & curl.exe -fsSL $urls[$reg] -o $p
    Import-Csv $p | ForEach-Object {
        $a = $_.Assignment.Trim().ToUpperInvariant()
        $org = $_.'Organization Name'.Trim()
        if ($a -match '^[0-9A-F]{6,9}$' -and $org) { $map[$a] = $org }
    }
}

$out = Join-Path $tmp 'oui.csv'
$map.GetEnumerator() | Sort-Object Name | ForEach-Object { "{0}`t{1}" -f $_.Key, $_.Value } |
    Set-Content -Path $out -Encoding ASCII

$gzPath = Join-Path $PSScriptRoot '..\src\Ipam\Resources\oui.csv.gz'
$bytes = [IO.File]::ReadAllBytes($out)
$fs = [IO.File]::Create($gzPath)
try {
    $gzip = New-Object IO.Compression.GZipStream($fs, [IO.Compression.CompressionMode]::Compress)
    try { $gzip.Write($bytes, 0, $bytes.Length) } finally { $gzip.Dispose() }
} finally { $fs.Dispose() }

$kb = [math]::Round($bytes.Length / 1KB, 1)
Write-Host "Wrote $gzPath : $($map.Count) prefixes, $kb KB uncompressed."
