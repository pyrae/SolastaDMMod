# build-package.ps1 - builds the two downloads:
#   SolastaDMMod-<version>-Setup.zip          (Setup wizard)
#   SolastaDMMod-<version>-Manual-Install.zip (manual install guide + files)
# 1. checks the inputs, 2. stages the files and the Setup payload, 3. compiles the Setup wizard
# with Inno Setup (ISCC), 4. writes a CHECKSUMS.txt in each download, zips both and prints each
# zip's path, size and SHA-256, plus Setup.exe's SHA-256.
# Only READS the game install. Works with Windows PowerShell 5.1 and PowerShell 7.

[CmdletBinding()]
param(
    [string]$Testers = 'C:\Dev\SolastaDMMod-testers',
    [string]$Game    = 'C:\Steam\steamapps\common\Slasta_COTM',
    [string]$OutDir  = 'C:\Dev\SolastaDMMod-package',
    [string]$Iscc    = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$Version    = '0.26.5'
$UbVersion  = '1.5.97.127'
$UbSha256   = 'B6C32F8FC9C1C0079421AC9106C38F51DB5445386340A63CF20B1174FC9A0C81'
$UmmZipName = 'UnityModManager-21-0-27-10-1706691146.zip'
$UbZipName  = "SolastaUnfinishedBusiness-$UbVersion.zip"
$SetupName  = "SolastaDMMod-$Version-Setup.exe"

$Here     = $PSScriptRoot
$UmmZip   = Join-Path $Testers $UmmZipName
$UbZip    = Join-Path $Testers $UbZipName
$DmDir    = Join-Path $Game 'Mods\SolastaDMMod'
$Settings = Join-Path $Game 'Mods\SolastaUnfinishedBusiness\Settings.xml'
$UmmConf  = Join-Path $Game 'Solasta_Data\Managed\UnityModManager\Config.xml'

$SetupTopName  = "SolastaDMMod-$Version-Setup"
$ManualTopName = "SolastaDMMod-$Version-Manual-Install"

function Step([string]$t) { Write-Host "-- $t" -ForegroundColor Cyan }
function Fail([string]$t) { throw "BUILD FAILED: $t" }
function Get-Sha([string]$p) { (Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash }

# ---- Inno Setup compiler
if (-not $Iscc) {
    foreach ($c in @((Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 7\ISCC.exe'),
                     'C:\Program Files\Inno Setup 7\ISCC.exe', 'C:\Program Files (x86)\Inno Setup 7\ISCC.exe')) {
        if (Test-Path -LiteralPath $c) { $Iscc = $c; break }
    }
}
if (-not $Iscc -or -not (Test-Path -LiteralPath $Iscc)) { Fail 'ISCC.exe (Inno Setup 7) not found; pass -Iscc <path>' }

# ---- checks on the inputs
Step 'Checking inputs'
foreach ($p in @($UmmZip, $UbZip, (Join-Path $DmDir 'SolastaDMMod.dll'), (Join-Path $DmDir 'Info.json'), $Settings, $UmmConf)) {
    if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { Fail "missing input $p" }
}
$sha = Get-Sha $UbZip
if ($sha -ne $UbSha256) { Fail "Unfinished Business zip sha256 is $sha, expected $UbSha256" }
Write-Host "   Unfinished Business zip sha256 OK ($sha)"
$dmInfo = Get-Content -LiteralPath (Join-Path $DmDir 'Info.json') -Raw | ConvertFrom-Json
if ($dmInfo.Version -ne $Version) { Fail "DM mod Info.json version is $($dmInfo.Version), expected $Version" }
Write-Host "   DM mod Info.json version OK ($($dmInfo.Version))"
Write-Host "   DM mod dll md5: $((Get-FileHash -LiteralPath (Join-Path $DmDir 'SolastaDMMod.dll') -Algorithm MD5).Hash)"
Write-Host "   Inno Setup compiler: $Iscc"

# ---- staging (inside the output folder, removed at the end)
if (-not (Test-Path -LiteralPath $OutDir)) { [void](New-Item -ItemType Directory -Path $OutDir) }
$Stage   = Join-Path $OutDir ('_build-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))
$SetupTop  = Join-Path $Stage $SetupTopName
$Manual    = Join-Path $Stage $ManualTopName
$Files     = Join-Path $Manual 'files'
$Payload   = Join-Path $Stage 'payload'
foreach ($d in @($SetupTop, (Join-Path $SetupTop 'LICENSES'), $Manual, (Join-Path $Manual 'LICENSES'), $Files,
                 (Join-Path $Files 'UnityModManager\Managed'),
                 (Join-Path $Files 'SolastaDMMod'), (Join-Path $Files 'Settings'),
                 (Join-Path $Payload 'umm_game'), (Join-Path $Payload 'umm_managed'), (Join-Path $Payload 'dm'),
                 (Join-Path $Payload 'settings'), (Join-Path $Payload 'ub'))) {
    [void](New-Item -ItemType Directory -Path $d -Force)
}
Step "Staging in $Stage"

# Text files: written with Windows line endings (CRLF).
function Copy-TextCrlf([string]$Src, [string]$Dst) {
    $t = [System.IO.File]::ReadAllText($Src)
    $t = ($t -replace "`r`n", "`n") -replace "`n", "`r`n"
    [System.IO.File]::WriteAllText($Dst, $t, (New-Object System.Text.UTF8Encoding $false))
}
Copy-TextCrlf (Join-Path $Here 'START HERE.txt') (Join-Path $SetupTop 'START HERE.txt')
Copy-TextCrlf (Join-Path $Here 'MANUAL INSTALL.txt') (Join-Path $Manual 'MANUAL INSTALL.txt')
foreach ($top in @($SetupTop, $Manual)) {
    Copy-TextCrlf (Join-Path $Here 'CREDITS.txt') (Join-Path $top 'CREDITS.txt')
    foreach ($f in @('UnfinishedBusiness-LICENSE.txt', 'UnityModManager-LICENSE.txt')) {
        Copy-TextCrlf (Join-Path $Here "LICENSES\$f") (Join-Path $top "LICENSES\$f")
    }
    # the DM mod's own license, taken from the repository root (one copy to keep up to date)
    Copy-TextCrlf (Join-Path $Here '..\LICENSE') (Join-Path $top 'LICENSES\SolastaDMMod-LICENSE.txt')
}

# ---- Manual-Install files\ (same content as the earlier package's files\ folder)
Copy-Item -LiteralPath $UmmZip -Destination (Join-Path $Files $UmmZipName)
Copy-Item -LiteralPath $UbZip  -Destination (Join-Path $Files $UbZipName)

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
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($e, (Join-Path $Files $ummMap[$k]))
    }
} finally { $z.Dispose() }

# doorstop_config.ini: exact bytes, CRLF, no newline after the last line.
$doorstop = "[General]`r`nenabled = true`r`ntarget_assembly = Solasta_Data\Managed\UnityModManager\UnityModManager.dll"
[System.IO.File]::WriteAllBytes((Join-Path $Files 'UnityModManager\doorstop_config.ini'), [System.Text.Encoding]::ASCII.GetBytes($doorstop))

# Config.xml: the Solasta profile as Unity Mod Manager writes it (byte copy).
Copy-Item -LiteralPath $UmmConf -Destination (Join-Path $Files 'UnityModManager\Managed\Config.xml')

# DM mod.
Copy-Item -LiteralPath (Join-Path $DmDir 'SolastaDMMod.dll') -Destination (Join-Path $Files 'SolastaDMMod\SolastaDMMod.dll')
Copy-Item -LiteralPath (Join-Path $DmDir 'Info.json')        -Destination (Join-Path $Files 'SolastaDMMod\Info.json')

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
$pyrae = Join-Path $Files 'Settings\Pyrae.xml'
[System.IO.File]::WriteAllText($pyrae, $newText, $enc)
$xml = New-Object System.Xml.XmlDocument
$xml.Load($pyrae)
$heroes = $xml.SelectSingleNode('/Settings/DefaultPartyHeroes')
if ($null -eq $heroes -or $heroes.ChildNodes.Count -ne 0) { Fail 'DefaultPartyHeroes is not empty in Pyrae.xml' }
$orig = New-Object System.Xml.XmlDocument
$orig.Load($Settings)
Write-Host "   Hero names removed: $($orig.SelectSingleNode('/Settings/DefaultPartyHeroes').ChildNodes.Count)"
Write-Host "   MaxAllowedClasses: $($xml.SelectSingleNode('/Settings/MaxAllowedClasses').InnerText)"

# ---- Setup payload: the same bytes as the Manual-Install files\, Unfinished Business unpacked
Step 'Staging the Setup payload'
Copy-Item -LiteralPath (Join-Path $Files 'UnityModManager\winhttp.dll')         -Destination (Join-Path $Payload 'umm_game')
Copy-Item -LiteralPath (Join-Path $Files 'UnityModManager\doorstop_config.ini') -Destination (Join-Path $Payload 'umm_game')
Copy-Item -Path (Join-Path $Files 'UnityModManager\Managed\*') -Destination (Join-Path $Payload 'umm_managed')
Copy-Item -Path (Join-Path $Files 'SolastaDMMod\*')            -Destination (Join-Path $Payload 'dm')
Copy-Item -LiteralPath $pyrae -Destination (Join-Path $Payload 'settings')
$ubTmp = Join-Path $Stage 'ub-unzip'
[System.IO.Compression.ZipFile]::ExtractToDirectory($UbZip, $ubTmp)
$ubSrc = Join-Path $ubTmp 'SolastaUnfinishedBusiness'
if (-not (Test-Path -LiteralPath (Join-Path $ubSrc 'Info.json'))) { Fail 'SolastaUnfinishedBusiness\Info.json not found in the Unfinished Business zip' }
Copy-Item -Path (Join-Path $ubSrc '*') -Destination (Join-Path $Payload 'ub') -Recurse
$ubCount = @(Get-ChildItem -LiteralPath (Join-Path $Payload 'ub') -Recurse -File).Count
Write-Host "   Unfinished Business files in the payload: $ubCount"

# ---- compile Setup
Step 'Compiling Setup with Inno Setup'
$issPath = Join-Path $Here 'setup\SolastaDMMod.iss'
& $Iscc /Q "/DPayload=$Payload" "/DOutDir=$SetupTop" $issPath
if ($LASTEXITCODE -ne 0) { Fail "ISCC exit code $LASTEXITCODE" }
$setupExe = Join-Path $SetupTop $SetupName
if (-not (Test-Path -LiteralPath $setupExe)) { Fail "$SetupName was not created" }
$setupSha = Get-Sha $setupExe
$setupLen = (Get-Item -LiteralPath $setupExe).Length

# ---- CHECKSUMS.txt in each download: SHA-256 of every other file in it
function Write-Checksums([string]$Top, [string]$Title) {
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.Add("SHA-256 checksums for $Title")
    $lines.Add('Check a file in PowerShell with:  Get-FileHash ".\<file name>"')
    $lines.Add('')
    foreach ($f in (Get-ChildItem -LiteralPath $Top -Recurse -File | Sort-Object FullName)) {
        if ($f.Name -eq 'CHECKSUMS.txt') { continue }
        $rel = $f.FullName.Substring($Top.Length).TrimStart('\')
        $lines.Add("$(Get-Sha $f.FullName)  $rel")
    }
    [System.IO.File]::WriteAllText((Join-Path $Top 'CHECKSUMS.txt'), (($lines -join "`r`n") + "`r`n"), (New-Object System.Text.UTF8Encoding $false))
}
Step 'Writing CHECKSUMS.txt'
Write-Checksums $SetupTop "Solasta DM Mod $Version - Setup download"
Write-Checksums $Manual  "Solasta DM Mod $Version - Manual-Install download"

# ---- zips (entries added one by one so their names use "/")
function New-PackageZip([string]$Top, [string]$TopName) {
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
    return $out
}
$setupZip  = New-PackageZip $SetupTop $SetupTopName
$manualZip = New-PackageZip $Manual $ManualTopName

Remove-Item -LiteralPath $Stage -Recurse -Force

Write-Host ''
foreach ($zp in @($setupZip, $manualZip)) {
    $info = Get-Item -LiteralPath $zp
    Write-Host "Zip:            $zp" -ForegroundColor Green
    Write-Host ("Size:           {0:N0} bytes ({1:N1} MB)" -f $info.Length, ($info.Length / 1MB)) -ForegroundColor Green
    Write-Host "Zip SHA256:     $(Get-Sha $zp)" -ForegroundColor Green
    Write-Host ''
}
Write-Host "Setup.exe:      $SetupName ($setupLen bytes, inside the Setup zip)" -ForegroundColor Green
Write-Host "Setup SHA256:   $setupSha" -ForegroundColor Green
