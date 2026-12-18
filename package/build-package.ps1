# build-package.ps1 - builds the one download, SolastaDMMod-<version>.zip (v0.30.0: the DM Mod only;
# Unity Mod Manager and Finishing Business come from their own pages, see START HERE.txt):
#   SolastaDMMod-<version>/START HERE.txt, CREDITS.txt, LICENSE.txt, CHECKSUMS.txt
#   SolastaDMMod-<version>/SolastaDMMod/SolastaDMMod.dll, Info.json
# 1. checks the inputs, 2. stages the files, 3. writes CHECKSUMS.txt, 4. zips and prints the zip's path,
# size and SHA-256. Only READS the DM Mod folder. Works with Windows PowerShell 5.1 and PowerShell 7.

[CmdletBinding()]
param(
    [string]$DmDir  = 'C:\Steam\steamapps\common\Slasta_COTM\Mods\SolastaDMMod',
    [string]$OutDir = 'C:\Dev\SolastaDMMod-package'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$Version = '0.30.0'
$TopName = "SolastaDMMod-$Version"
$Here    = $PSScriptRoot

function Step([string]$t) { Write-Host "-- $t" -ForegroundColor Cyan }
function Fail([string]$t) { throw "BUILD FAILED: $t" }
function Get-Sha([string]$p) { (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash }

# ---- checks on the inputs
Step 'Checking inputs'
foreach ($p in @((Join-Path $DmDir 'SolastaDMMod.dll'), (Join-Path $DmDir 'Info.json'),
                 (Join-Path $Here 'START HERE.txt'), (Join-Path $Here 'CREDITS.txt'), (Join-Path $Here '..\LICENSE'))) {
    if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { Fail "missing input $p" }
}
$dmInfo = Get-Content -LiteralPath (Join-Path $DmDir 'Info.json') -Raw | ConvertFrom-Json
if ($dmInfo.Version -ne $Version) { Fail "DM mod Info.json version is $($dmInfo.Version), expected $Version" }
if ($dmInfo.PSObject.Properties.Name -contains 'Requirements') { Fail 'Info.json still has "Requirements" (0.30.0 checks Finishing Business itself)' }
Write-Host "   DM mod Info.json version OK ($($dmInfo.Version))"
Write-Host "   DM mod dll SHA-256: $(Get-Sha (Join-Path $DmDir 'SolastaDMMod.dll'))"

# ---- staging (inside the output folder, removed at the end)
if (-not (Test-Path -LiteralPath $OutDir)) { [void](New-Item -ItemType Directory -Path $OutDir) }
$Stage = Join-Path $OutDir ('_build-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$Top   = Join-Path $Stage $TopName
[void](New-Item -ItemType Directory -Path (Join-Path $Top 'SolastaDMMod') -Force)
Step "Staging in $Stage"

# Text files: written with Windows line endings (CRLF); "<version>" filled in.
function Copy-TextCrlf([string]$Src, [string]$Dst) {
    $t = [System.IO.File]::ReadAllText($Src)
    $t = ($t -replace "`r`n", "`n") -replace "`n", "`r`n"
    $t = $t.Replace('<version>', $Version)
    [System.IO.File]::WriteAllText($Dst, $t, (New-Object System.Text.UTF8Encoding $false))
}
Copy-TextCrlf (Join-Path $Here 'START HERE.txt') (Join-Path $Top 'START HERE.txt')
Copy-TextCrlf (Join-Path $Here 'CREDITS.txt')    (Join-Path $Top 'CREDITS.txt')
Copy-TextCrlf (Join-Path $Here '..\LICENSE')     (Join-Path $Top 'LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $DmDir 'SolastaDMMod.dll') -Destination (Join-Path $Top 'SolastaDMMod\SolastaDMMod.dll')
Copy-Item -LiteralPath (Join-Path $DmDir 'Info.json')        -Destination (Join-Path $Top 'SolastaDMMod\Info.json')

# ---- CHECKSUMS.txt: SHA-256 of every other file in the download
Step 'Writing CHECKSUMS.txt'
$lines = New-Object System.Collections.Generic.List[string]
$lines.Add("SHA-256 checksums for Solasta DM Mod $Version")
$lines.Add('Check a file in PowerShell with:  Get-FileHash ".\<file name>"')
$lines.Add('')
foreach ($f in (Get-ChildItem -LiteralPath $Top -Recurse -File | Sort-Object FullName)) {
    $rel = $f.FullName.Substring($Top.Length).TrimStart('\')
    $lines.Add("$(Get-Sha $f.FullName)  $rel")
}
[System.IO.File]::WriteAllText((Join-Path $Top 'CHECKSUMS.txt'), (($lines -join "`r`n") + "`r`n"), (New-Object System.Text.UTF8Encoding $false))

# ---- zip (entries added one by one so their names use "/")
$out = Join-Path $OutDir "$TopName.zip"
Step "Zipping to $out"
if (Test-Path -LiteralPath $out) { Remove-Item -LiteralPath $out -Force }
$fs = [System.IO.File]::Open($out, [System.IO.FileMode]::CreateNew)
$za = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($f in (Get-ChildItem -LiteralPath $Top -Recurse -File | Sort-Object FullName)) {
        $rel = $TopName + '/' + $f.FullName.Substring($Top.Length).TrimStart('\').Replace('\', '/')
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($za, $f.FullName, $rel, [System.IO.Compression.CompressionLevel]::Optimal)
    }
} finally { $za.Dispose(); $fs.Dispose() }
$z = [System.IO.Compression.ZipFile]::OpenRead($out)
try {
    $names = @($z.Entries | ForEach-Object { $_.FullName })
    $bad = @($names | Where-Object { $_ -notlike "$TopName/*" -or $_ -like '*\*' })
    if ($bad.Count -gt 0) { Fail "unexpected entry names in $($out): $($bad -join ', ')" }
    Write-Host "   Entries: $($names.Count)"
    $names | ForEach-Object { Write-Host "     $_" }
} finally { $z.Dispose() }

Remove-Item -LiteralPath $Stage -Recurse -Force

$info = Get-Item -LiteralPath $out
Write-Host ''
Write-Host "Zip:            $out" -ForegroundColor Green
Write-Host ("Size:           {0:N0} bytes ({1:N1} KB)" -f $info.Length, ($info.Length / 1KB)) -ForegroundColor Green
Write-Host "Zip SHA256:     $(Get-Sha $out)" -ForegroundColor Green
