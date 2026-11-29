# build-package.ps1 - builds SolastaDMMod-Package-<version>.zip
# Assembles the package from the files in this folder plus the inputs below,
# checks them, zips the result and prints its size and sha256.
# Only READS the game install. Works with Windows PowerShell 5.1 and PowerShell 7.

[CmdletBinding()]
param(
    [string]$Testers = 'C:\Dev\SolastaDMMod-testers',
    [string]$Game    = 'C:\Steam\steamapps\common\Slasta_COTM',
    [string]$OutDir  = 'C:\Dev\SolastaDMMod-package'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$Version   = '0.23.4'
$UbVersion = '1.5.97.127'
$UbSha256  = 'B6C32F8FC9C1C0079421AC9106C38F51DB5445386340A63CF20B1174FC9A0C81'
$UmmZipName = 'UnityModManager-21-0-27-10-1706691146.zip'
$UbZipName  = "SolastaUnfinishedBusiness-$UbVersion.zip"

$Here     = $PSScriptRoot
$UmmZip   = Join-Path $Testers $UmmZipName
$UbZip    = Join-Path $Testers $UbZipName
$DmDir    = Join-Path $Game 'Mods\SolastaDMMod'
$Settings = Join-Path $Game 'Mods\SolastaUnfinishedBusiness\Settings.xml'
$UmmConf  = Join-Path $Game 'Solasta_Data\Managed\UnityModManager\Config.xml'

$TopName = "SolastaDMMod-Package-$Version"
$OutZip  = Join-Path $OutDir "$TopName.zip"

function Step([string]$t) { Write-Host "-- $t" -ForegroundColor Cyan }
function Fail([string]$t) { throw "BUILD FAILED: $t" }

# ---- checks on the inputs
Step 'Checking inputs'
foreach ($p in @($UmmZip, $UbZip, (Join-Path $DmDir 'SolastaDMMod.dll'), (Join-Path $DmDir 'Info.json'), $Settings, $UmmConf)) {
    if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { Fail "missing input $p" }
}
$sha = (Get-FileHash -LiteralPath $UbZip -Algorithm SHA256).Hash
if ($sha -ne $UbSha256) { Fail "Unfinished Business zip sha256 is $sha, expected $UbSha256" }
Write-Host "   Unfinished Business zip sha256 OK ($sha)"
$dmInfo = Get-Content -LiteralPath (Join-Path $DmDir 'Info.json') -Raw | ConvertFrom-Json
if ($dmInfo.Version -ne $Version) { Fail "DM mod Info.json version is $($dmInfo.Version), expected $Version" }
Write-Host "   DM mod Info.json version OK ($($dmInfo.Version))"
Write-Host "   DM mod dll md5: $((Get-FileHash -LiteralPath (Join-Path $DmDir 'SolastaDMMod.dll') -Algorithm MD5).Hash)"

# ---- staging folder
$Stage = Join-Path ([System.IO.Path]::GetTempPath()) ("SolastaDMMod-package-build-" + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$Top   = Join-Path $Stage $TopName
$FilesDir = Join-Path $Top 'files'
foreach ($d in @($Top, (Join-Path $Top 'LICENSES'), $FilesDir, (Join-Path $FilesDir 'UnityModManager\Managed'),
                 (Join-Path $FilesDir 'SolastaDMMod'), (Join-Path $FilesDir 'Settings'))) {
    [void](New-Item -ItemType Directory -Path $d -Force)
}
Step "Staging in $Stage"

# Text files: written with Windows line endings (CRLF).
function Copy-TextCrlf([string]$Src, [string]$Dst) {
    $t = [System.IO.File]::ReadAllText($Src)
    $t = ($t -replace "`r`n", "`n") -replace "`n", "`r`n"
    [System.IO.File]::WriteAllText($Dst, $t, (New-Object System.Text.UTF8Encoding $false))
}
foreach ($f in @('START HERE.txt', 'Install.bat', 'Install.ps1', 'MANUAL INSTALL.txt', 'CREDITS.txt')) {
    Copy-TextCrlf (Join-Path $Here $f) (Join-Path $Top $f)
}
foreach ($f in @('UnfinishedBusiness-LICENSE.txt', 'UnityModManager-LICENSE.txt')) {
    Copy-TextCrlf (Join-Path $Here "LICENSES\$f") (Join-Path $Top "LICENSES\$f")
}

# Official zips, untouched.
Copy-Item -LiteralPath $UmmZip -Destination (Join-Path $FilesDir $UmmZipName)
Copy-Item -LiteralPath $UbZip  -Destination (Join-Path $FilesDir $UbZipName)

# Unity Mod Manager files taken from the official installer.
$ummMap = [ordered]@{
    'UnityModManagerInstaller/winhttp_x64.dll'     = 'UnityModManager\winhttp.dll'
    'UnityModManagerInstaller/0Harmony.dll'        = 'UnityModManager\Managed\0Harmony.dll'
    'UnityModManagerInstaller/dnlib.dll'           = 'UnityModManager\Managed\dnlib.dll'
    'UnityModManagerInstaller/UnityModManager.dll' = 'UnityModManager\Managed\UnityModManager.dll'
    'UnityModManagerInstaller/UnityModManager.xml' = 'UnityModManager\Managed\UnityModManager.xml'
}
$z = [System.IO.Compression.ZipFile]::OpenRead($UmmZip)
try {
    foreach ($k in $ummMap.Keys) {
        $e = $z.GetEntry($k)
        if ($null -eq $e) { Fail "$k not found in $UmmZipName" }
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($e, (Join-Path $FilesDir $ummMap[$k]))
    }
} finally { $z.Dispose() }

# doorstop_config.ini: exact bytes, CRLF, no newline after the last line.
$doorstop = "[General]`r`nenabled = true`r`ntarget_assembly = Solasta_Data\Managed\UnityModManager\UnityModManager.dll"
[System.IO.File]::WriteAllBytes((Join-Path $FilesDir 'UnityModManager\doorstop_config.ini'), [System.Text.Encoding]::ASCII.GetBytes($doorstop))

# Config.xml: the Solasta profile as Unity Mod Manager writes it (byte copy).
Copy-Item -LiteralPath $UmmConf -Destination (Join-Path $FilesDir 'UnityModManager\Managed\Config.xml')

# DM mod.
Copy-Item -LiteralPath (Join-Path $DmDir 'SolastaDMMod.dll') -Destination (Join-Path $FilesDir 'SolastaDMMod\SolastaDMMod.dll')
Copy-Item -LiteralPath (Join-Path $DmDir 'Info.json')        -Destination (Join-Path $FilesDir 'SolastaDMMod\Info.json')

# DM settings: the DM's Settings.xml with the DefaultPartyHeroes list emptied, nothing else changed.
Step 'Making Settings\Pyrae.xml'
$bytes = [System.IO.File]::ReadAllBytes($Settings)
$hasBom = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
$enc = New-Object System.Text.UTF8Encoding $hasBom
$text = $enc.GetString($bytes)
if ($hasBom) { $text = $text.Substring(1) }
$rx = [regex]'(?s)<DefaultPartyHeroes>.*?</DefaultPartyHeroes>|<DefaultPartyHeroes\s*/>'
$hits = $rx.Matches($text).Count
if ($hits -ne 1) { Fail "expected exactly one DefaultPartyHeroes element in Settings.xml, found $hits" }
$newText = $rx.Replace($text, '<DefaultPartyHeroes />', 1)
$pyrae = Join-Path $FilesDir 'Settings\Pyrae.xml'
[System.IO.File]::WriteAllText($pyrae, $newText, $enc)
$xml = New-Object System.Xml.XmlDocument
$xml.Load($pyrae)
$heroes = $xml.SelectSingleNode('/Settings/DefaultPartyHeroes')
if ($null -eq $heroes -or $heroes.ChildNodes.Count -ne 0) { Fail 'DefaultPartyHeroes is not empty in Pyrae.xml' }
$orig = New-Object System.Xml.XmlDocument
$orig.Load($Settings)
Write-Host "   Hero names removed: $($orig.SelectSingleNode('/Settings/DefaultPartyHeroes').ChildNodes.Count)"
Write-Host "   MaxAllowedClasses: $($xml.SelectSingleNode('/Settings/MaxAllowedClasses').InnerText)"
Write-Host "   Lines changed vs the DM's Settings.xml: $((Compare-Object ($text -split "`r?`n") ($newText -split "`r?`n")).Count) (removed/added lines)"

# ---- zip
Step "Zipping to $OutZip"
if (-not (Test-Path -LiteralPath $OutDir)) { [void](New-Item -ItemType Directory -Path $OutDir) }
if (Test-Path -LiteralPath $OutZip) { Remove-Item -LiteralPath $OutZip -Force }
# Entries are added one by one so their names use "/" (Windows PowerShell 5.1's
# ZipFile.CreateFromDirectory writes "\", which other unzip tools mishandle).
$fs = [System.IO.File]::Open($OutZip, [System.IO.FileMode]::CreateNew)
$za = New-Object System.IO.Compression.ZipArchive($fs, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    foreach ($f in (Get-ChildItem -LiteralPath $Top -Recurse -File | Sort-Object FullName)) {
        $rel = $TopName + '/' + $f.FullName.Substring($Top.Length).TrimStart('\').Replace('\', '/')
        [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile($za, $f.FullName, $rel, [System.IO.Compression.CompressionLevel]::Optimal)
    }
} finally { $za.Dispose(); $fs.Dispose() }

# ---- check the zip
$z = [System.IO.Compression.ZipFile]::OpenRead($OutZip)
try {
    $names = @($z.Entries | ForEach-Object { $_.FullName })
    $bad = @($names | Where-Object { $_ -notlike "$TopName/*" -or $_ -like '*\*' })
    if ($bad.Count -gt 0) { Fail "unexpected entry names in the zip: $($bad -join ', ')" }
    Write-Host "   Entries: $($names.Count)"
    $names | ForEach-Object { Write-Host "     $_" }
} finally { $z.Dispose() }

Remove-Item -LiteralPath $Stage -Recurse -Force

$info = Get-Item -LiteralPath $OutZip
Write-Host ''
Write-Host "Package: $OutZip" -ForegroundColor Green
Write-Host ("Size:    {0:N0} bytes ({1:N1} MB)" -f $info.Length, ($info.Length / 1MB)) -ForegroundColor Green
Write-Host "SHA256:  $((Get-FileHash -LiteralPath $OutZip -Algorithm SHA256).Hash)" -ForegroundColor Green
