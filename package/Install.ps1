# Install.ps1 - Solasta DM Mod package installer
# Installs Unity Mod Manager 0.27.10, Unfinished Business 1.5.97.127, the DM's
# Unfinished Business settings and Solasta DM Mod 0.23.4 into a Solasta game folder.
# Works with Windows PowerShell 5.1. Run it through Install.bat.
#
# Never deletes a player's files: anything replaced is first renamed with a
# ".backup-YYYYMMDD-HHMMSS" suffix. Replaced mod folders are moved to
# <game>\Mods-backups\ so Unity Mod Manager doesn't load them as extra mods.
# Every step is written to install-log.txt.
#
# Testing options:
#   -GamePath "<folder>"  use this game folder (skips the search)
#   -DryRun               only print what would be done, change nothing
#
# Exit codes: 0 = finished, 10 = stopped on purpose, 11 = unexpected error.
# (Install.bat uses them to know whether the window still needs to stay open.)

[CmdletBinding()]
param(
    [string]$GamePath,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2.0

# ---------------------------------------------------------------- settings --
$DmModVersion  = '0.23.4'
$UmmVersion    = '0.27.10'
$UmmMinVersion = '0.24.0'
$UbVersion     = '1.5.97.127'
$UbZipName     = 'SolastaUnfinishedBusiness-1.5.97.127.zip'
$DmSettings    = 'Pyrae.xml'

$Here    = $PSScriptRoot
$Files   = Join-Path $Here 'files'
$LogPath = Join-Path $Here 'install-log.txt'
$Stamp   = Get-Date -Format 'yyyyMMdd-HHmmss'

$UmmGameFiles    = @('winhttp.dll', 'doorstop_config.ini')
$UmmManagedFiles = @('0Harmony.dll', 'dnlib.dll', 'UnityModManager.dll', 'UnityModManager.xml', 'Config.xml')

$Installed = New-Object System.Collections.Generic.List[string]
$Kept      = New-Object System.Collections.Generic.List[string]
$BackedUp  = New-Object System.Collections.Generic.List[string]
$Notes     = New-Object System.Collections.Generic.List[string]

# ----------------------------------------------------------------- helpers --
function Write-Log([string]$Text) {
    $line = '{0}  {1}' -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Text
    try { Add-Content -LiteralPath $LogPath -Value $line -Encoding UTF8 } catch { }
}

function Write-Msg([string]$Text, [string]$Color) {
    if ($Color) { Write-Host $Text -ForegroundColor $Color } else { Write-Host $Text }
    Write-Log $Text
}

function Write-Heading([string]$Text) {
    Write-Host ''
    Write-Msg "== $Text ==" 'Cyan'
}

function Read-Answer([string]$Prompt) {
    $a = Read-Host $Prompt
    if ($null -eq $a) { return $null }
    return $a.Trim()
}

function Read-YesNo([string]$Question) {
    Write-Log "QUESTION: $Question"
    for ($try = 0; $try -lt 5; $try++) {
        $a = Read-Answer "$Question (Y/N)"
        if ($null -ne $a) {
            $a = $a.ToLower()
            if ($a -eq 'y' -or $a -eq 'yes') { Write-Log 'ANSWER: yes'; return $true }
            if ($a -eq 'n' -or $a -eq 'no')  { Write-Log 'ANSWER: no';  return $false }
        }
        Write-Host 'Please type Y for yes or N for no, then press Enter.'
    }
    Stop-Install 'No answer was given, so the installer stopped. Nothing else was changed.'
}

function Wait-Enter([string]$Text = 'Press Enter to close this window') {
    [void](Read-Host $Text)
}

function Stop-Install([string]$Text) {
    Write-Host ''
    Write-Msg $Text 'Red'
    Write-Log 'STOPPED.'
    Wait-Enter
    exit 10
}

function ConvertTo-Version([string]$Text) {
    if (-not $Text) { return $null }
    $m = [regex]::Match($Text, '\d+(\.\d+){0,3}')
    if (-not $m.Success) { return $null }
    $p = @($m.Value.Split('.') | ForEach-Object { [int]$_ })
    while ($p.Count -lt 4) { $p += 0 }
    return New-Object System.Version $p[0], $p[1], $p[2], $p[3]
}

function Get-FileSha([string]$Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
}

function New-Folder([string]$Path) {
    if (Test-Path -LiteralPath $Path -PathType Container) { return }
    if ($DryRun) { Write-Msg "  [dry run] would create folder $Path"; return }
    [void](New-Item -ItemType Directory -Path $Path -Force)
    Write-Msg "  Created folder $Path"
    $Installed.Add("Folder $Path")
}

# Renames a file or folder to "<name>.backup-<stamp>" and returns the new full path.
# With -BackupDir the backup is moved into that folder instead of staying next to
# the original. Mod folders use this: Unity Mod Manager reads the Info.json of every
# folder inside Mods, so a backup left there would load as a second copy of the mod.
function Backup-Item([string]$Path, [string]$BackupDir) {
    if ($BackupDir) { $base = Join-Path $BackupDir (Split-Path $Path -Leaf) } else { $base = $Path }
    $backup = "$base.backup-$Stamp"
    $n = 2
    while (Test-Path -LiteralPath $backup) { $backup = "$base.backup-$Stamp-$n"; $n++ }
    if ($BackupDir) { $shown = $backup } else { $shown = Split-Path $backup -Leaf }
    if ($DryRun) {
        Write-Msg "  [dry run] would back up $Path as $shown"
        return $backup
    }
    if ($BackupDir) {
        if (-not (Test-Path -LiteralPath $BackupDir -PathType Container)) {
            [void](New-Item -ItemType Directory -Path $BackupDir)
            Write-Msg "  Created folder $BackupDir"
        }
        Move-Item -LiteralPath $Path -Destination $backup
    } else {
        Rename-Item -LiteralPath $Path -NewName (Split-Path $backup -Leaf)
    }
    Write-Msg "  Backed up $Path as $shown"
    $BackedUp.Add("$Path -> $shown")
    return $backup
}

# Copies one file. If the destination already holds the same file it is kept;
# if it holds a different file, that file is backed up first.
function Copy-PackageFile([string]$Source, [string]$Dest, [string]$Label) {
    if (Test-Path -LiteralPath $Dest -PathType Leaf) {
        if ((Get-FileSha $Source) -eq (Get-FileSha $Dest)) {
            Write-Msg "  Kept $Label (already the right file)"
            $Kept.Add("$Label ($Dest)")
            return
        }
        [void](Backup-Item $Dest)
    }
    if ($DryRun) { Write-Msg "  [dry run] would copy $Label to $Dest"; return }
    Copy-Item -LiteralPath $Source -Destination $Dest
    Write-Msg "  Installed $Label"
    $Installed.Add("$Label ($Dest)")
}

# ------------------------------------------------------ step 1: game folder --
function Find-GameFolders {
    $found = New-Object System.Collections.Generic.List[string]
    $roots = New-Object System.Collections.Generic.List[string]

    try {
        $sp = (Get-ItemProperty -Path 'HKCU:\Software\Valve\Steam' -Name 'SteamPath' -ErrorAction Stop).SteamPath
        if ($sp) {
            $sp = $sp -replace '/', '\'
            $roots.Add($sp)
            $vdf = Join-Path $sp 'steamapps\libraryfolders.vdf'
            if (Test-Path -LiteralPath $vdf) {
                $text = Get-Content -LiteralPath $vdf -Raw
                foreach ($m in [regex]::Matches($text, '"path"\s+"([^"]+)"')) {
                    $roots.Add(($m.Groups[1].Value -replace '\\\\', '\'))
                }
            }
        }
    } catch {
        Write-Log "Steam was not found in the registry ($($_.Exception.Message))"
    }

    $candidates = New-Object System.Collections.Generic.List[string]
    foreach ($r in $roots) { $candidates.Add((Join-Path $r 'steamapps\common\Slasta_COTM')) }

    try {
        foreach ($key in (Get-ChildItem -Path 'HKLM:\SOFTWARE\WOW6432Node\GOG.com\Games' -ErrorAction Stop)) {
            $props = Get-ItemProperty -LiteralPath $key.PSPath
            if ($props.PSObject.Properties['gameName'] -and $props.PSObject.Properties['path'] -and
                ([string]$props.gameName) -like '*Solasta*') {
                $candidates.Add([string]$props.path)
            }
        }
    } catch {
        Write-Log "GOG games were not found in the registry ($($_.Exception.Message))"
    }

    foreach ($c in $candidates) {
        if (-not $c) { continue }
        if (-not (Test-Path -LiteralPath (Join-Path $c 'Solasta.exe') -PathType Leaf)) { continue }
        $full = [System.IO.Path]::GetFullPath($c).TrimEnd('\')
        $dupe = $false
        foreach ($f in $found) { if ($f -ieq $full) { $dupe = $true } }
        if (-not $dupe) { $found.Add($full) }
    }
    return $found.ToArray()
}

function Select-GameFolder {
    Write-Msg 'Looking for Solasta in your Steam and GOG folders...'
    $list = @(Find-GameFolders)

    if ($list.Count -eq 1) {
        Write-Msg "Found Solasta here: $($list[0])"
        if (Read-YesNo 'Install into this folder?') { return $list[0] }
    } elseif ($list.Count -gt 1) {
        Write-Msg 'Found Solasta in more than one place:'
        for ($i = 0; $i -lt $list.Count; $i++) { Write-Msg ("  {0}. {1}" -f ($i + 1), $list[$i]) }
        for ($try = 0; $try -lt 5; $try++) {
            $a = Read-Answer 'Type the number of the folder to install into, or N to pick a folder yourself'
            Write-Log "ANSWER: $a"
            if ($null -eq $a) { continue }
            if ($a -ieq 'n') { break }
            $num = 0
            if ([int]::TryParse($a, [ref]$num) -and $num -ge 1 -and $num -le $list.Count) { return $list[$num - 1] }
            Write-Host "Please type a number from 1 to $($list.Count), or N."
        }
    } else {
        Write-Msg "Couldn't find Solasta automatically."
    }

    Add-Type -AssemblyName System.Windows.Forms
    while ($true) {
        Write-Msg 'A folder window will open. Pick your Solasta game folder (the one with Solasta.exe in it).'
        $owner = New-Object System.Windows.Forms.Form
        $owner.TopMost = $true
        $dlg = New-Object System.Windows.Forms.FolderBrowserDialog
        $dlg.Description = 'Pick your Solasta game folder (the one with Solasta.exe in it)'
        $dlg.ShowNewFolderButton = $false
        $result = $dlg.ShowDialog($owner)
        $owner.Dispose()
        if ($result -ne [System.Windows.Forms.DialogResult]::OK) {
            Stop-Install 'No folder was picked, so nothing was installed. Run Install.bat again when you know where Solasta is, or follow MANUAL INSTALL.txt.'
        }
        if (Test-Path -LiteralPath (Join-Path $dlg.SelectedPath 'Solasta.exe') -PathType Leaf) {
            return $dlg.SelectedPath
        }
        Write-Msg "That folder doesn't have Solasta.exe in it. Please pick the folder that does." 'Yellow'
    }
}

# ------------------------------------------------------------------- main --
try {
    Write-Log '------------------------------------------------------------'
    Write-Log "Solasta DM Mod package installer $DmModVersion started. DryRun=$DryRun GamePath='$GamePath'"
    Write-Host ''
    Write-Host "Solasta DM Mod $DmModVersion - installer" -ForegroundColor Cyan
    Write-Host "This puts Unity Mod Manager $UmmVersion, Unfinished Business $UbVersion,"
    Write-Host "the DM's Unfinished Business settings and Solasta DM Mod $DmModVersion into your game."
    Write-Host 'Nothing is deleted: anything replaced is kept with a ".backup-..." name.'
    if ($DryRun) { Write-Msg 'DRY RUN: nothing will be changed, this only shows what would happen.' 'Yellow' }

    # The package must be unzipped whole.
    $needed = @(
        (Join-Path $Files $UbZipName),
        (Join-Path $Files 'SolastaDMMod\SolastaDMMod.dll'),
        (Join-Path $Files 'SolastaDMMod\Info.json'),
        (Join-Path $Files "Settings\$DmSettings")
    )
    foreach ($f in $UmmGameFiles)    { $needed += (Join-Path $Files "UnityModManager\$f") }
    foreach ($f in $UmmManagedFiles) { $needed += (Join-Path $Files "UnityModManager\Managed\$f") }
    foreach ($f in $needed) {
        if (-not (Test-Path -LiteralPath $f -PathType Leaf)) {
            Stop-Install "A package file is missing: $f`nPlease unzip the WHOLE package first (right-click the zip -> Extract All), then run Install.bat from the unzipped folder."
        }
    }

    # Step 1 - game folder
    Write-Heading 'Step 1 of 7: find your Solasta game folder'
    if ($GamePath) {
        if (-not (Test-Path -LiteralPath (Join-Path $GamePath 'Solasta.exe') -PathType Leaf)) {
            Stop-Install "There's no Solasta.exe in $GamePath. Nothing was changed."
        }
        $Game = [System.IO.Path]::GetFullPath($GamePath).TrimEnd('\')
    } else {
        $Game = Select-GameFolder
    }
    Write-Msg "Game folder: $Game"

    # Step 2 - game must be closed
    Write-Heading 'Step 2 of 7: make sure Solasta is closed'
    $waits = 0
    while (@(Get-Process -Name 'Solasta' -ErrorAction SilentlyContinue).Count -gt 0) {
        if ($DryRun) { Write-Msg '  [dry run] Solasta is running; a real install would wait for you to close it.' 'Yellow'; break }
        $waits++
        if ($waits -gt 5) { Stop-Install 'Solasta is still running, so the installer stopped. Nothing was changed. Close the game and run Install.bat again.' }
        Write-Msg 'Solasta is running. Please close the game completely, then press Enter.' 'Yellow'
        $a = Read-Host 'Press Enter once Solasta is closed'
        if ($null -eq $a) { $waits = 99 }
    }
    Write-Msg 'Solasta is not running. Good.'

    # Can we write to the game folder?
    if (-not $DryRun) {
        $probe = Join-Path $Game ("dmmod-write-test-$Stamp.tmp")
        try {
            [System.IO.File]::WriteAllText($probe, 'test')
            Remove-Item -LiteralPath $probe -Force
        } catch {
            Stop-Install "Windows won't let the installer write to $Game.`nRight-click Install.bat and choose 'Run as administrator', or follow MANUAL INSTALL.txt. Nothing was changed."
        }
    }

    # Step 3 - Unity Mod Manager
    Write-Heading "Step 3 of 7: Unity Mod Manager $UmmVersion"
    $ummDir  = Join-Path $Game 'Solasta_Data\Managed\UnityModManager'
    $ummDll  = Join-Path $ummDir 'UnityModManager.dll'
    $winhttp = Join-Path $Game 'winhttp.dll'
    $ummSrc  = Join-Path $Files 'UnityModManager'
    $installUmm = $false

    if ((Test-Path -LiteralPath $ummDir -PathType Container) -and -not (Test-Path -LiteralPath $winhttp -PathType Leaf)) {
        Stop-Install ("Unity Mod Manager seems to be installed with its other method (""Assembly""), which this installer doesn't handle.`n" +
            "Nothing was changed. Either follow MANUAL INSTALL.txt, or uninstall Unity Mod Manager first`n" +
            "(run UnityModManager.exe, pick Solasta, click Uninstall) and then run Install.bat again.")
    }

    if (-not (Test-Path -LiteralPath $ummDll -PathType Leaf)) {
        Write-Msg 'Unity Mod Manager is not installed yet. Installing it.'
        $installUmm = $true
    } else {
        $raw = [System.Diagnostics.FileVersionInfo]::GetVersionInfo($ummDll).FileVersion
        $have = ConvertTo-Version $raw
        Write-Msg "Unity Mod Manager $raw is already installed."
        if ($null -eq $have) {
            Stop-Install "Couldn't read the version of $ummDll. Nothing was changed. Please follow MANUAL INSTALL.txt."
        }
        if ($have -ge (ConvertTo-Version $UmmMinVersion) -and $have -le (ConvertTo-Version $UmmVersion)) {
            Write-Msg "That version works with Unfinished Business, so it's left as it is."
            $Kept.Add("Unity Mod Manager $raw")
        } else {
            if ($have -gt (ConvertTo-Version $UmmVersion)) { $why = 'newer' } else { $why = 'older' }
            Write-Msg "That version is $why than Unfinished Business supports: it only works with Unity Mod Manager $UmmMinVersion to $UmmVersion." 'Yellow'
            if (Read-YesNo "Replace it with Unity Mod Manager ${UmmVersion}? (The current files are kept as backups.)") {
                $installUmm = $true
            } else {
                Stop-Install "Unity Mod Manager was left as it is, so the installer stopped. Unfinished Business won't load with Unity Mod Manager $raw. Nothing else was changed."
            }
        }
    }

    if ($installUmm) {
        New-Folder $ummDir
        foreach ($f in $UmmGameFiles)    { Copy-PackageFile (Join-Path $ummSrc $f) (Join-Path $Game $f)   $f }
        foreach ($f in $UmmManagedFiles) { Copy-PackageFile (Join-Path $ummSrc "Managed\$f") (Join-Path $ummDir $f) "Unity Mod Manager $f" }
    }

    # Step 4 - Mods folder
    Write-Heading 'Step 4 of 7: Mods folder'
    $mods = Join-Path $Game 'Mods'
    $modsBackups = Join-Path $Game 'Mods-backups'   # folder backups go here, outside Mods
    if (Test-Path -LiteralPath $mods -PathType Container) { Write-Msg 'The Mods folder is already there.' } else { New-Folder $mods }

    # Step 5 - Unfinished Business
    Write-Heading "Step 5 of 7: Unfinished Business $UbVersion"
    $ubDir  = Join-Path $mods 'SolastaUnfinishedBusiness'
    $ubInfo = Join-Path $ubDir 'Info.json'
    $ubZip  = Join-Path $Files $UbZipName
    $extractUb = $false
    $oldUb = $null

    if (-not (Test-Path -LiteralPath $ubInfo -PathType Leaf)) {
        if (Test-Path -LiteralPath $ubDir) {
            Write-Msg 'There is a SolastaUnfinishedBusiness folder, but it has no Info.json, so it looks incomplete.' 'Yellow'
            $oldUb = Backup-Item $ubDir $modsBackups
        } else {
            Write-Msg 'Unfinished Business is not installed yet. Installing it.'
        }
        $extractUb = $true
    } else {
        $have = [string]((Get-Content -LiteralPath $ubInfo -Raw | ConvertFrom-Json).Version)
        if ($have -eq $UbVersion) {
            Write-Msg "Unfinished Business $have is already installed. Leaving it as it is."
            $Kept.Add("Unfinished Business $have")
        } else {
            Write-Msg "Unfinished Business $have is installed. The DM uses $UbVersion." 'Yellow'
            if (Read-YesNo "Replace it with Unfinished Business ${UbVersion}? (Your old folder is kept as a backup in Mods-backups and your settings are carried over.)") {
                $oldUb = Backup-Item $ubDir $modsBackups
                $extractUb = $true
            } else {
                $w = "Unfinished Business $have was kept. Your version must match the DM's ($UbVersion), or the game can go out of sync."
                Write-Msg $w 'Yellow'
                $Notes.Add($w)
                $Kept.Add("Unfinished Business $have (different from the DM's $UbVersion)")
            }
        }
    }

    if ($extractUb) {
        if ($DryRun) {
            Write-Msg "  [dry run] would unzip $UbZipName into $mods"
        } else {
            Write-Msg '  Unzipping Unfinished Business (this can take a minute)...'
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            [System.IO.Compression.ZipFile]::ExtractToDirectory($ubZip, $mods)
            if (-not (Test-Path -LiteralPath $ubInfo -PathType Leaf)) {
                Stop-Install "Unzipping Unfinished Business didn't give $ubInfo. Please follow MANUAL INSTALL.txt."
            }
            Write-Msg "  Installed Unfinished Business $UbVersion"
            $Installed.Add("Unfinished Business $UbVersion ($ubDir)")
        }

        # Carry the player's own settings over from the old folder.
        if ($oldUb) {
            if ($DryRun) {
                Write-Msg '  [dry run] would copy your Settings.xml and Settings folder from the old Unfinished Business folder into the new one'
            } else {
                $srcSettingsXml = Join-Path $oldUb 'Settings.xml'
                if (Test-Path -LiteralPath $srcSettingsXml -PathType Leaf) {
                    Copy-Item -LiteralPath $srcSettingsXml -Destination (Join-Path $ubDir 'Settings.xml')
                    Write-Msg '  Carried over your Settings.xml'
                    $Kept.Add("Your Unfinished Business Settings.xml (copied from the old folder)")
                }
                $oldSetDir = Join-Path $oldUb 'Settings'
                $newSetDir = Join-Path $ubDir 'Settings'
                if (Test-Path -LiteralPath $oldSetDir -PathType Container) {
                    if (-not (Test-Path -LiteralPath $newSetDir)) { [void](New-Item -ItemType Directory -Path $newSetDir) }
                    foreach ($f in (Get-ChildItem -LiteralPath $oldSetDir -File -Recurse)) {
                        $rel = $f.FullName.Substring($oldSetDir.Length).TrimStart('\')
                        $dest = Join-Path $newSetDir $rel
                        if (Test-Path -LiteralPath $dest) {
                            Write-Msg "  Settings\$rel comes with the new Unfinished Business, so the new one is used (your old copy is in the backup folder)."
                            continue
                        }
                        $destDir = Split-Path $dest -Parent
                        if (-not (Test-Path -LiteralPath $destDir)) { [void](New-Item -ItemType Directory -Path $destDir) }
                        Copy-Item -LiteralPath $f.FullName -Destination $dest
                        Write-Msg "  Carried over Settings\$rel"
                        $Kept.Add("Your Settings\$rel (copied from the old folder)")
                    }
                }
            }
        }
    }

    # Step 6 - DM's settings
    Write-Heading "Step 6 of 7: the DM's Unfinished Business settings"
    $setDir    = Join-Path $ubDir 'Settings'
    $active    = Join-Path $ubDir 'Settings.xml'
    $dmSetSrc  = Join-Path $Files "Settings\$DmSettings"
    New-Folder $setDir
    Copy-PackageFile $dmSetSrc (Join-Path $setDir $DmSettings) "DM settings file Settings\$DmSettings"

    if (-not (Test-Path -LiteralPath $active -PathType Leaf)) {
        Write-Msg 'No Unfinished Business settings yet, so the DM''s settings are used from the start.'
        Copy-PackageFile $dmSetSrc $active "DM settings as Settings.xml"
    } elseif ((Get-FileSha $dmSetSrc) -eq (Get-FileSha $active)) {
        Write-Msg 'You already use the DM''s settings.'
        $Kept.Add("Settings.xml (already the DM's settings)")
    } else {
        if (Read-YesNo "Use the DM's Unfinished Business settings? Your current settings will be kept as a backup.") {
            Copy-PackageFile $dmSetSrc $active "DM settings as Settings.xml"
        } else {
            Write-Msg 'Your own settings were kept.'
            $Kept.Add('Your own Unfinished Business Settings.xml')
            $Notes.Add("To load the DM's settings later: start Solasta, press Ctrl+F10 -> Unfinished Business -> Multiplayer section -> load an exported setting -> pick $($DmSettings -replace '\.xml$','') -> restart the game.")
        }
    }

    # Step 7 - DM mod
    Write-Heading "Step 7 of 7: Solasta DM Mod $DmModVersion"
    $dmDir = Join-Path $mods 'SolastaDMMod'
    New-Folder $dmDir
    Copy-PackageFile (Join-Path $Files 'SolastaDMMod\SolastaDMMod.dll') (Join-Path $dmDir 'SolastaDMMod.dll') 'SolastaDMMod.dll'
    Copy-PackageFile (Join-Path $Files 'SolastaDMMod\Info.json')        (Join-Path $dmDir 'Info.json')        'DM mod Info.json'

    # Summary
    Write-Heading 'Summary'
    if ($DryRun) { Write-Msg 'DRY RUN - nothing was changed.' 'Yellow' }
    Write-Msg 'Installed:'
    if ($Installed.Count -eq 0) { Write-Msg '  (nothing new)' } else { foreach ($x in $Installed) { Write-Msg "  $x" } }
    Write-Msg 'Kept as it was:'
    if ($Kept.Count -eq 0) { Write-Msg '  (nothing)' } else { foreach ($x in $Kept) { Write-Msg "  $x" } }
    Write-Msg 'Backed up (renamed, not deleted):'
    if ($BackedUp.Count -eq 0) { Write-Msg '  (nothing)' } else { foreach ($x in $BackedUp) { Write-Msg "  $x" } }
    if ($Notes.Count -gt 0) {
        Write-Msg 'Please note:' 'Yellow'
        foreach ($x in $Notes) { Write-Msg "  $x" 'Yellow' }
    }
    Write-Host ''
    Write-Msg "Start Solasta, press Ctrl+F10, and check: Unfinished Business $UbVersion, Solasta DM Mod $DmModVersion." 'Green'
    Write-Msg "A log of everything is in $LogPath"
    Write-Log 'FINISHED.'
    Wait-Enter
    exit 0
} catch {
    Write-Host ''
    Write-Msg "Something went wrong: $($_.Exception.Message)" 'Red'
    Write-Log "ERROR DETAILS: $($_ | Out-String)"
    Write-Msg 'Anything already replaced has a ".backup-..." copy next to it. You can follow MANUAL INSTALL.txt instead, and send install-log.txt to the DM.' 'Red'
    Wait-Enter
    exit 11
}
