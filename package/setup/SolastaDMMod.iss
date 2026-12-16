; SolastaDMMod.iss - Setup wizard for the Solasta DM Mod package (Inno Setup 7)
;
; Installs Unity Mod Manager 0.27.10 (DoorstopProxy files), Unfinished Business 1.5.97.127,
; the DM's Unfinished Business settings and Solasta DM Mod into a Solasta game folder.
; Same behaviour as the earlier Install.ps1: never deletes a player's file; replaced files get
; a ".backup-YYYYMMDD-HHMMSS" suffix next to the original; replaced mod folders are moved to
; <game>\Mods-backups (Unity Mod Manager reads every folder in Mods, so a backup left there
; would load as a second copy of the mod). Identical files are kept, not copied again.
;
; Built by package\build-package.ps1, which passes:
;   /DPayload=<folder with umm_game, umm_managed, dm, settings, ub>   /DOutDir=<output folder>
;
; Silent use: Setup.exe /VERYSILENT /SUPPRESSMSGBOXES /DIR="<game folder>" [/LOG=<file>]
;   Question defaults when message boxes are suppressed: replace another Unity Mod Manager
;   version = Yes, replace another Unfinished Business version = Yes, use the DM's settings = Yes.
; Uninstall: unins000.exe [/VERYSILENT /SUPPRESSMSGBOXES] [/REMOVEUB] [/REMOVEUMM]
;   /REMOVEUB and /REMOVEUMM tick the two uninstall checkboxes (for silent/test runs).

#define AppVer "0.26.5"
#define UmmVer "0.27.10"
#define UbVer "1.5.97.127"

#ifndef Payload
  #error Payload is not defined. Build with package\build-package.ps1.
#endif
#ifndef OutDir
  #define OutDir "Output"
#endif

[Setup]
AppId={{84C25294-D722-4376-9922-F7F9E5D19482}
AppName=Solasta DM Mod
AppVersion={#AppVer}
AppVerName=Solasta DM Mod {#AppVer}
AppPublisher=Pyrae
AppPublisherURL=https://github.com/pyrae/SolastaDMMod
AppSupportURL=https://github.com/pyrae/SolastaDMMod/wiki
UninstallDisplayName=Solasta DM Mod
UninstallFilesDir={autoappdata}\Solasta DM Mod
DefaultDirName={code:GetDefaultGameDir}
AppendDefaultDirName=no
DirExistsWarning=no
DisableDirPage=no
DisableWelcomePage=no
DisableReadyPage=no
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=commandline
SetupLogging=yes
CloseApplications=no
RestartApplications=no
WizardStyle=modern
Compression=lzma2/max
SolidCompression=yes
OutputDir={#OutDir}
OutputBaseFilename=SolastaDMMod-{#AppVer}-Setup
VersionInfoVersion={#AppVer}.0
VersionInfoProductName=Solasta DM Mod
VersionInfoDescription=Solasta DM Mod {#AppVer} Setup
VersionInfoCompany=Pyrae

[Messages]
SetupWindowTitle=Solasta DM Mod {#AppVer} Setup
UninstallAppFullTitle=Solasta DM Mod Uninstall
WelcomeLabel1=Welcome to Solasta DM Mod {#AppVer} Setup
WelcomeLabel2=This sets up Solasta so you can join a game run by a live Dungeon Master (DM). It installs Unity Mod Manager {#UmmVer}, Unfinished Business {#UbVer}, Solasta DM Mod {#AppVer} and the DM's Unfinished Business settings into your Solasta game folder. Nothing is deleted: anything Setup replaces is kept as a backup.%n%nPlease close Solasta before you continue.%n%nSolasta DM Mod is by Pyrae. Unity Mod Manager (by newman55) and Unfinished Business (by its authors) are included under the MIT License - see CREDITS.txt.
WizardSelectDir=Game folder
SelectDirDesc=Where is Solasta installed?
SelectDirLabel3=Setup installs into your Solasta game folder: the folder that contains Solasta.exe.
SelectDirBrowseLabel=If the folder below is right, click Next. If not, click Browse and pick the folder that contains Solasta.exe.
ReadyLabel1=Setup is ready to set up Solasta DM Mod in your game folder.
ReadyLabel2a=Click Install to continue, or click Back to change the game folder.
FinishedHeadingLabel=Solasta DM Mod is set up
ConfirmUninstall=Remove %1 from your Solasta game folder?
UninstalledAll=%1 was removed from your Solasta game folder.

[Files]
; Single files: extracted to {tmp} and copied by [Code], which keeps identical files and backs up different ones.
Source: "{#Payload}\umm_game\*";    DestDir: "{tmp}\pkg_umm_game";    Flags: dontcopy
Source: "{#Payload}\umm_managed\*"; DestDir: "{tmp}\pkg_umm_managed"; Flags: dontcopy
Source: "{#Payload}\dm\*";          DestDir: "{tmp}\pkg_dm";          Flags: dontcopy
Source: "{#Payload}\settings\*";    DestDir: "{tmp}\pkg_settings";    Flags: dontcopy
; Unfinished Business, unchanged: installed only when it's missing or the player agreed to replace it.
; Removed only by the uninstaller's "Also remove Unfinished Business" checkbox ([Code]).
Source: "{#Payload}\ub\*"; DestDir: "{app}\Mods\SolastaUnfinishedBusiness"; Check: NeedUbInstall; Flags: recursesubdirs createallsubdirs ignoreversion uninsneveruninstall

[Code]
const
  UMM_VER = '{#UmmVer}';
  UB_VER = '{#UbVer}';
  DM_VER = '{#AppVer}';
  DM_SETTINGS = 'Pyrae.xml';

var
  LogText, Stamp, GameDir, ModsDir, UbDir, DmDir, UmmDir, FoundDirs: String;
  ListInstalled, ListKept, ListBackedUp, ListNotes: String;
  DoInstallUmm, DoInstallUb, UbMoveOld, PayloadReady, RemoveUb, RemoveUmm: Boolean;
  UbOldPath: String;
  SettingsAction: Integer; { 1 = none yet: install as Settings.xml, 2 = already the DM's, 3 = replace, 4 = keep own }

{ ------------------------------------------------------------------ helpers }

procedure AddLog(const S: String);
begin
  Log(S);
  LogText := LogText + GetDateTimeString('yyyy/mm/dd hh:nn:ss', '-', ':') + '  ' + S + #13#10;
end;

procedure AddItem(var L: String; const S: String);
begin
  L := L + S + #13#10;
end;

procedure LogList(const Title, L: String);
var
  T: String;
  P: Integer;
begin
  AddLog(Title);
  if L = '' then begin
    AddLog('  (nothing)');
    Exit;
  end;
  T := L;
  while T <> '' do begin
    P := Pos(#13#10, T);
    if P = 0 then begin
      AddLog('  ' + T);
      T := '';
    end else begin
      AddLog('  ' + Copy(T, 1, P - 1));
      T := Copy(T, P + 2, Length(T));
    end;
  end;
end;

procedure FlushLog;
begin
  if DirExists(DmDir) then
    SaveStringToFile(DmDir + '\install-log.txt', LogText, True);
end;

function NeedUbInstall: Boolean;
begin
  Result := DoInstallUb;
end;

function Pkg(const Sub, Name: String): String;
begin
  Result := ExpandConstant('{tmp}\pkg_' + Sub + '\' + Name);
end;

function SameFile(const A, B: String): Boolean;
begin
  Result := False;
  if FileExists(A) then
    if FileExists(B) then
      Result := GetSHA256OfFile(A) = GetSHA256OfFile(B);
end;

{ Reads "Version": "x" from an Info.json. }
function ReadJsonVersion(const FileName: String): String;
var
  A: AnsiString;
  T: String;
  P, Q: Integer;
begin
  Result := '';
  if not LoadStringFromFile(FileName, A) then Exit;
  T := String(A);
  P := Pos('"Version"', T);
  if P = 0 then Exit;
  T := Copy(T, P + 9, Length(T));
  P := Pos('"', T);
  if P = 0 then Exit;
  T := Copy(T, P + 1, Length(T));
  Q := Pos('"', T);
  if Q = 0 then Exit;
  Result := Copy(T, 1, Q - 1);
end;

{ Where a backup of Path goes: next to it, or inside BackupDir when given. }
function BackupTarget(const Path, BackupDir: String): String;
var
  Base: String;
  N: Integer;
begin
  if BackupDir <> '' then
    Base := AddBackslash(BackupDir) + ExtractFileName(Path)
  else
    Base := Path;
  Result := Base + '.backup-' + Stamp;
  N := 2;
  while FileExists(Result) or DirExists(Result) do begin
    Result := Base + '.backup-' + Stamp + '-' + IntToStr(N);
    N := N + 1;
  end;
end;

procedure BackupItem(const Path, Target: String);
var
  Shown: String;
begin
  if not DirExists(ExtractFileDir(Target)) then begin
    if not ForceDirectories(ExtractFileDir(Target)) then
      RaiseException('Could not create the folder ' + ExtractFileDir(Target));
    AddLog('  Created folder ' + ExtractFileDir(Target));
  end;
  if not RenameFile(Path, Target) then
    RaiseException('Could not back up ' + Path + ' as ' + Target);
  if CompareText(ExtractFileDir(Path), ExtractFileDir(Target)) = 0 then
    Shown := ExtractFileName(Target)
  else
    Shown := Target;
  AddLog('  Backed up ' + Path + ' as ' + Shown);
  AddItem(ListBackedUp, Path + ' -> ' + Shown);
end;

{ Copies one file. Same file already there: kept. Different file there: backed up first. }
procedure CopyPkg(const Src, Dest, Lbl: String);
begin
  if FileExists(Dest) then begin
    if SameFile(Src, Dest) then begin
      AddLog('  Kept ' + Lbl + ' (already the right file)');
      AddItem(ListKept, Lbl + ' (' + Dest + ')');
      Exit;
    end;
    BackupItem(Dest, BackupTarget(Dest, ''));
  end;
  if not FileCopy(Src, Dest, True) then
    RaiseException('Could not copy ' + Lbl + ' to ' + Dest);
  AddLog('  Installed ' + Lbl);
  AddItem(ListInstalled, Lbl + ' (' + Dest + ')');
end;

procedure MakeFolder(const Dir: String);
begin
  if DirExists(Dir) then Exit;
  if not ForceDirectories(Dir) then
    RaiseException('Could not create the folder ' + Dir);
  AddLog('  Created folder ' + Dir);
  AddItem(ListInstalled, 'Folder ' + Dir);
end;

{ Copies the player's old Settings\ files into the new Unfinished Business folder,
  except files the new Unfinished Business ships itself. }
procedure CarryOverDir(const OldDir, NewDir, Rel: String);
var
  FR: TFindRec;
  S, D: String;
begin
  if FindFirst(AddBackslash(OldDir) + '*', FR) then begin
    try
      repeat
        if (FR.Name <> '.') and (FR.Name <> '..') then begin
          S := AddBackslash(OldDir) + FR.Name;
          D := AddBackslash(NewDir) + FR.Name;
          if (FR.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
            CarryOverDir(S, D, Rel + FR.Name + '\')
          else if FileExists(D) then
            AddLog('  Settings\' + Rel + FR.Name + ' comes with the new Unfinished Business, so the new one is used (your old copy is in the backup folder).')
          else begin
            ForceDirectories(NewDir);
            if not FileCopy(S, D, True) then
              RaiseException('Could not copy ' + S + ' to ' + D);
            AddLog('  Carried over Settings\' + Rel + FR.Name);
            AddItem(ListKept, 'Your Settings\' + Rel + FR.Name + ' (copied from the old folder)');
          end;
        end;
      until not FindNext(FR);
    finally
      FindClose(FR);
    end;
  end;
end;

function IsSolastaRunning: Boolean;
var
  Locator, Service, Found: Variant;
begin
  Result := False;
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('.', 'root\CIMV2');
    Found := Service.ExecQuery('SELECT ProcessId FROM Win32_Process WHERE Name = ''Solasta.exe''');
    Result := Found.Count > 0;
  except
    AddLog('Could not check whether Solasta is running: ' + GetExceptionMessage);
  end;
end;

procedure ExtractPayload;
begin
  if PayloadReady then Exit;
  if (ExtractTemporaryFiles('{tmp}\pkg_umm_game\*') <> 2) or
     (ExtractTemporaryFiles('{tmp}\pkg_umm_managed\*') <> 5) or
     (ExtractTemporaryFiles('{tmp}\pkg_dm\*') <> 2) or
     (ExtractTemporaryFiles('{tmp}\pkg_settings\*') <> 1) then
    RaiseException('Setup could not unpack its own files.');
  PayloadReady := True;
end;

{ ------------------------------------------------------- game folder page }

procedure AddCandidate(const Dir: String);
var
  D: String;
begin
  D := RemoveBackslashUnlessRoot(Trim(Dir));
  if D = '' then Exit;
  if not FileExists(AddBackslash(D) + 'Solasta.exe') then Exit;
  if Pos(#13 + Uppercase(D) + #13, #13 + Uppercase(FoundDirs)) > 0 then Exit;
  FoundDirs := FoundDirs + D + #13;
end;

function GetDefaultGameDir(Param: String): String;
var
  SteamPath, T, V, GN, GP: String;
  A: AnsiString;
  P, Q, I: Integer;
  Names: TArrayOfString;
begin
  FoundDirs := '';
  if RegQueryStringValue(HKCU, 'Software\Valve\Steam', 'SteamPath', SteamPath) then begin
    StringChangeEx(SteamPath, '/', '\', True);
    AddCandidate(AddBackslash(SteamPath) + 'steamapps\common\Slasta_COTM');
    if LoadStringFromFile(AddBackslash(SteamPath) + 'steamapps\libraryfolders.vdf', A) then begin
      T := String(A);
      while True do begin
        P := Pos('"path"', T);
        if P = 0 then Break;
        T := Copy(T, P + 6, Length(T));
        P := Pos('"', T);
        if P = 0 then Break;
        T := Copy(T, P + 1, Length(T));
        Q := Pos('"', T);
        if Q = 0 then Break;
        V := Copy(T, 1, Q - 1);
        T := Copy(T, Q + 1, Length(T));
        StringChangeEx(V, '\\', '\', True);
        AddCandidate(AddBackslash(V) + 'steamapps\common\Slasta_COTM');
      end;
    end;
  end;
  if RegGetSubkeyNames(HKLM32, 'SOFTWARE\GOG.com\Games', Names) then
    for I := 0 to GetArrayLength(Names) - 1 do
      if RegQueryStringValue(HKLM32, 'SOFTWARE\GOG.com\Games\' + Names[I], 'gameName', GN) then
        if Pos('SOLASTA', Uppercase(GN)) > 0 then
          if RegQueryStringValue(HKLM32, 'SOFTWARE\GOG.com\Games\' + Names[I], 'path', GP) then
            AddCandidate(GP);
  Log('Solasta folders found: ' + FoundDirs);
  if FoundDirs <> '' then
    Result := Copy(FoundDirs, 1, Pos(#13, FoundDirs) - 1)
  else
    Result := ExpandConstant('{commonpf32}') + '\Steam\steamapps\common\Slasta_COTM';
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID = wpSelectDir then
    if not FileExists(AddBackslash(WizardDirValue) + 'Solasta.exe') then begin
      SuppressibleMsgBox('This folder doesn''t have Solasta.exe in it:' + #13#10#13#10 + WizardDirValue + #13#10#13#10 +
        'Please click Browse and pick your Solasta game folder (the folder that contains Solasta.exe).', mbError, MB_OK, IDOK);
      Result := False;
    end;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := 'Game folder:' + NewLine + Space + WizardDirValue + NewLine + NewLine +
    'Setup checks and, where needed, installs:' + NewLine +
    Space + 'Unity Mod Manager ' + UMM_VER + NewLine +
    Space + 'Unfinished Business ' + UB_VER + NewLine +
    Space + 'the DM''s Unfinished Business settings' + NewLine +
    Space + 'Solasta DM Mod ' + DM_VER + NewLine + NewLine +
    'If something is already there, Setup may ask you a question first.' + NewLine +
    'Nothing is deleted: anything Setup replaces is kept as a backup.';
end;

{ ------------------------------------------- checks and questions (step 1, 2 + decisions) }

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Raw, Have, W, Probe: String;
  V: Int64;
begin
  Result := '';
  LogText := '';
  ListInstalled := '';
  ListKept := '';
  ListBackedUp := '';
  ListNotes := '';
  DoInstallUmm := False;
  DoInstallUb := False;
  UbMoveOld := False;
  UbOldPath := '';
  SettingsAction := 0;
  Stamp := GetDateTimeString('yyyymmdd-hhnnss', #0, #0);
  GameDir := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  ModsDir := GameDir + '\Mods';
  UbDir := ModsDir + '\SolastaUnfinishedBusiness';
  DmDir := ModsDir + '\SolastaDMMod';
  UmmDir := GameDir + '\Solasta_Data\Managed\UnityModManager';

  AddLog('------------------------------------------------------------');
  AddLog('Solasta DM Mod ' + DM_VER + ' Setup started. Game folder: ' + GameDir);
  if IsAdmin then AddLog('Setup is running with administrator rights.') else AddLog('Setup is running without administrator rights.');

  if not FileExists(GameDir + '\Solasta.exe') then begin
    Result := 'There''s no Solasta.exe in ' + GameDir + '. Click Back and pick your Solasta game folder. Nothing was changed.';
    AddLog(Result);
    Exit;
  end;

  { Step 1 }
  AddLog('== Step 1 of 7: make sure Solasta is closed ==');
  while IsSolastaRunning do begin
    AddLog('Solasta is running.');
    if SuppressibleMsgBox('Solasta is running.' + #13#10#13#10 + 'Please close the game completely, then click Retry.',
         mbError, MB_RETRYCANCEL, IDCANCEL) <> IDRETRY then begin
      Result := 'Solasta is still running, so nothing was installed. Close the game, then click Back and Next to try again.';
      AddLog(Result);
      Exit;
    end;
  end;
  AddLog('Solasta is not running. Good.');

  { Step 2 }
  AddLog('== Step 2 of 7: check that Setup can write to the game folder ==');
  Probe := GameDir + '\dmmod-write-test-' + Stamp + '.tmp';
  if not SaveStringToFile(Probe, 'test', False) then begin
    Result := 'Windows won''t let Setup write to ' + GameDir + '.' + #13#10#13#10 +
      'Close Setup, then right-click SolastaDMMod-' + DM_VER + '-Setup.exe and choose "Run as administrator". ' +
      'You can also install by hand with the separate Manual-Install download. Nothing was changed.';
    AddLog(Result);
    Exit;
  end;
  DeleteFile(Probe);
  AddLog('Setup can write to the game folder. Good.');

  ExtractPayload;

  { Decisions for steps 3, 5 and 6 - all questions are asked here, before anything is changed }
  AddLog('== Checking what is already installed ==');

  if DirExists(UmmDir) and not FileExists(GameDir + '\winhttp.dll') then begin
    Result := 'Unity Mod Manager seems to be installed with its other method ("Assembly"), which Setup doesn''t handle. Nothing was changed.' + #13#10#13#10 +
      'Either install by hand with the separate Manual-Install download, or uninstall Unity Mod Manager first (run UnityModManager.exe, pick Solasta, click Uninstall) and then run Setup again.';
    AddLog(Result);
    Exit;
  end;
  if not FileExists(UmmDir + '\UnityModManager.dll') then begin
    AddLog('Unity Mod Manager is not installed yet. It will be installed.');
    DoInstallUmm := True;
  end else begin
    if not GetVersionNumbersString(UmmDir + '\UnityModManager.dll', Raw) then Raw := '(unknown version)';
    if not GetPackedVersion(UmmDir + '\UnityModManager.dll', V) then begin
      Result := 'Couldn''t read the version of ' + UmmDir + '\UnityModManager.dll. Nothing was changed. Please install by hand with the separate Manual-Install download.';
      AddLog(Result);
      Exit;
    end;
    AddLog('Unity Mod Manager ' + Raw + ' is already installed.');
    if (ComparePackedVersion(V, PackVersionComponents(0, 24, 0, 0)) >= 0) and
       (ComparePackedVersion(V, PackVersionComponents(0, 27, 10, 0)) <= 0) then begin
      AddLog('That version works with Unfinished Business, so it''s left as it is.');
      AddItem(ListKept, 'Unity Mod Manager ' + Raw);
    end else begin
      AddLog('That version doesn''t work with Unfinished Business: it only works with Unity Mod Manager 0.24.0 to ' + UMM_VER + '.');
      W := 'Replace it with Unity Mod Manager ' + UMM_VER + '? (The current files are kept as backups.)';
      AddLog('QUESTION: ' + W);
      if SuppressibleMsgBox('Unity Mod Manager ' + Raw + ' is installed, but Unfinished Business only works with Unity Mod Manager 0.24.0 to ' + UMM_VER + '.' + #13#10#13#10 + W,
           mbConfirmation, MB_YESNO, IDYES) = IDYES then begin
        AddLog('ANSWER: yes');
        DoInstallUmm := True;
      end else begin
        AddLog('ANSWER: no');
        Result := 'Unity Mod Manager was left as it is, so nothing was installed. Unfinished Business won''t load with Unity Mod Manager ' + Raw + '.';
        AddLog(Result);
        Exit;
      end;
    end;
  end;

  if not FileExists(UbDir + '\Info.json') then begin
    if DirExists(UbDir) then begin
      AddLog('There is a SolastaUnfinishedBusiness folder, but it has no Info.json, so it looks incomplete. It will be moved to Mods-backups.');
      UbMoveOld := True;
    end else
      AddLog('Unfinished Business is not installed yet. It will be installed.');
    DoInstallUb := True;
  end else begin
    Have := ReadJsonVersion(UbDir + '\Info.json');
    if Have = UB_VER then begin
      AddLog('Unfinished Business ' + Have + ' is already installed. It''s left as it is.');
      AddItem(ListKept, 'Unfinished Business ' + Have);
    end else begin
      AddLog('Unfinished Business ' + Have + ' is installed. The DM uses ' + UB_VER + '.');
      W := 'Replace it with Unfinished Business ' + UB_VER + '? (Your old folder is kept as a backup in Mods-backups and your settings are carried over.)';
      AddLog('QUESTION: ' + W);
      if SuppressibleMsgBox('Unfinished Business ' + Have + ' is installed. The DM uses ' + UB_VER + '.' + #13#10#13#10 + W,
           mbConfirmation, MB_YESNO, IDYES) = IDYES then begin
        AddLog('ANSWER: yes');
        UbMoveOld := True;
        DoInstallUb := True;
      end else begin
        AddLog('ANSWER: no');
        W := 'Unfinished Business ' + Have + ' was kept. Your version must match the DM''s (' + UB_VER + '), or the game can go out of sync.';
        AddLog(W);
        AddItem(ListNotes, W);
        AddItem(ListKept, 'Unfinished Business ' + Have + ' (different from the DM''s ' + UB_VER + ')');
      end;
    end;
  end;
  if UbMoveOld then UbOldPath := BackupTarget(UbDir, GameDir + '\Mods-backups');

  { The Settings.xml that will be active before step 6: the current one (carried over if UB is replaced). }
  if not FileExists(UbDir + '\Settings.xml') then
    SettingsAction := 1
  else if SameFile(Pkg('settings', DM_SETTINGS), UbDir + '\Settings.xml') then
    SettingsAction := 2
  else begin
    W := 'Use the DM''s Unfinished Business settings? Your current settings will be kept as a backup.';
    AddLog('QUESTION: ' + W);
    if SuppressibleMsgBox(W, mbConfirmation, MB_YESNO, IDYES) = IDYES then begin
      AddLog('ANSWER: yes');
      SettingsAction := 3;
    end else begin
      AddLog('ANSWER: no');
      SettingsAction := 4;
    end;
  end;
end;

{ ------------------------------------------------------------ install steps 3-7 }

procedure DoInstallStart;
begin
  { Step 3 }
  AddLog('== Step 3 of 7: Unity Mod Manager ' + UMM_VER + ' ==');
  if DoInstallUmm then begin
    MakeFolder(UmmDir);
    CopyPkg(Pkg('umm_game', 'winhttp.dll'), GameDir + '\winhttp.dll', 'winhttp.dll');
    CopyPkg(Pkg('umm_game', 'doorstop_config.ini'), GameDir + '\doorstop_config.ini', 'doorstop_config.ini');
    CopyPkg(Pkg('umm_managed', '0Harmony.dll'), UmmDir + '\0Harmony.dll', 'Unity Mod Manager 0Harmony.dll');
    CopyPkg(Pkg('umm_managed', 'dnlib.dll'), UmmDir + '\dnlib.dll', 'Unity Mod Manager dnlib.dll');
    CopyPkg(Pkg('umm_managed', 'UnityModManager.dll'), UmmDir + '\UnityModManager.dll', 'Unity Mod Manager UnityModManager.dll');
    CopyPkg(Pkg('umm_managed', 'UnityModManager.xml'), UmmDir + '\UnityModManager.xml', 'Unity Mod Manager UnityModManager.xml');
    CopyPkg(Pkg('umm_managed', 'Config.xml'), UmmDir + '\Config.xml', 'Unity Mod Manager Config.xml');
  end else
    AddLog('Already fine, nothing to do.');

  { Step 4 }
  AddLog('== Step 4 of 7: Mods folder ==');
  if DirExists(ModsDir) then AddLog('The Mods folder is already there.') else MakeFolder(ModsDir);

  { Step 5, first half: move the old folder away; [Files] then installs the new one }
  AddLog('== Step 5 of 7: Unfinished Business ' + UB_VER + ' ==');
  if UbMoveOld then BackupItem(UbDir, UbOldPath);
  if DoInstallUb then
    AddLog('  Installing Unfinished Business ' + UB_VER + ' (this can take a minute)...')
  else
    AddLog('Nothing to install.');
end;

procedure DoInstallFinish;
begin
  { Step 5, second half }
  if DoInstallUb then begin
    if not FileExists(UbDir + '\Info.json') then
      RaiseException('Installing Unfinished Business didn''t give ' + UbDir + '\Info.json.');
    AddLog('  Installed Unfinished Business ' + UB_VER);
    AddItem(ListInstalled, 'Unfinished Business ' + UB_VER + ' (' + UbDir + ')');
    if UbMoveOld then begin
      if FileExists(UbOldPath + '\Settings.xml') then begin
        if not FileCopy(UbOldPath + '\Settings.xml', UbDir + '\Settings.xml', True) then
          RaiseException('Could not copy your Settings.xml from ' + UbOldPath);
        AddLog('  Carried over your Settings.xml');
        AddItem(ListKept, 'Your Unfinished Business Settings.xml (copied from the old folder)');
      end;
      if DirExists(UbOldPath + '\Settings') then
        CarryOverDir(UbOldPath + '\Settings', UbDir + '\Settings', '');
    end;
  end;

  { Step 6 }
  AddLog('== Step 6 of 7: the DM''s Unfinished Business settings ==');
  MakeFolder(UbDir + '\Settings');
  CopyPkg(Pkg('settings', DM_SETTINGS), UbDir + '\Settings\' + DM_SETTINGS, 'DM settings file Settings\' + DM_SETTINGS);
  case SettingsAction of
    1: begin
         AddLog('No Unfinished Business settings yet, so the DM''s settings are used from the start.');
         CopyPkg(Pkg('settings', DM_SETTINGS), UbDir + '\Settings.xml', 'DM settings as Settings.xml');
       end;
    2: begin
         AddLog('You already use the DM''s settings.');
         AddItem(ListKept, 'Settings.xml (already the DM''s settings)');
       end;
    3: CopyPkg(Pkg('settings', DM_SETTINGS), UbDir + '\Settings.xml', 'DM settings as Settings.xml');
    4: begin
         AddLog('Your own settings were kept.');
         AddItem(ListKept, 'Your own Unfinished Business Settings.xml');
         AddItem(ListNotes, 'To load the DM''s settings later: start Solasta, press Ctrl+F10 -> Unfinished Business -> Multiplayer section -> load an exported setting -> pick Pyrae -> restart the game.');
       end;
  end;

  { Step 7 }
  AddLog('== Step 7 of 7: Solasta DM Mod ' + DM_VER + ' ==');
  MakeFolder(DmDir);
  CopyPkg(Pkg('dm', 'SolastaDMMod.dll'), DmDir + '\SolastaDMMod.dll', 'SolastaDMMod.dll');
  CopyPkg(Pkg('dm', 'Info.json'), DmDir + '\Info.json', 'DM mod Info.json');

  { Summary }
  AddLog('== Summary ==');
  LogList('Installed:', ListInstalled);
  LogList('Kept as it was:', ListKept);
  LogList('Backed up (renamed or moved, not deleted):', ListBackedUp);
  if ListNotes <> '' then LogList('Please note:', ListNotes);
  AddLog('Start Solasta, press Ctrl+F10, and check: Unfinished Business ' + UB_VER + ', Solasta DM Mod ' + DM_VER + '.');
  AddLog('FINISHED.');
  FlushLog;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  try
    if CurStep = ssInstall then DoInstallStart
    else if CurStep = ssPostInstall then DoInstallFinish;
  except
    AddLog('ERROR: ' + GetExceptionMessage);
    AddLog('Anything already replaced has a ".backup-..." copy next to it (mod folders: in Mods-backups). You can install by hand with the separate Manual-Install download instead.');
    FlushLog;
    RaiseException(GetExceptionMessage);
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  S: String;
begin
  if CurPageID = wpFinished then begin
    S := 'Solasta DM Mod ' + DM_VER + ' is set up in:' + #13#10 + GameDir + #13#10#13#10 +
      'Start Solasta, press Ctrl+F10, and check: Unfinished Business ' + UB_VER + ', Solasta DM Mod ' + DM_VER + '.';
    if ListNotes <> '' then
      S := S + #13#10#13#10 + 'Please note:' + #13#10 + ListNotes;
    S := S + #13#10#13#10 + 'A log of everything is in Mods\SolastaDMMod\install-log.txt.';
    WizardForm.FinishedLabel.Caption := S;
    WizardForm.FinishedLabel.AdjustHeight;
  end;
end;

{ ------------------------------------------------------------------- uninstall }

function HasParam(const P: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), P) = 0 then Result := True;
end;

function ShowUninstallOptions: Boolean;
var
  Form: TSetupForm;
  Lbl: TNewStaticText;
  CbUb, CbUmm: TNewCheckBox;
  OkButton, CancelButton: TNewButton;
  W: Integer;
begin
  Form := CreateCustomForm(440, 200, False, True);
  try
    Form.Caption := 'Solasta DM Mod Uninstall';

    Lbl := TNewStaticText.Create(Form);
    Lbl.Parent := Form;
    Lbl.Left := ScaleX(12);
    Lbl.Top := ScaleY(12);
    Lbl.Width := Form.ClientWidth - ScaleX(24);
    Lbl.WordWrap := True;
    Lbl.Caption := 'This removes Solasta DM Mod from your Solasta game folder. Its logs, exports and campaign names are kept.' + #13#10#13#10 +
      'You can also remove these (they''re kept unless you tick them):';
    Lbl.AdjustHeight;

    CbUb := TNewCheckBox.Create(Form);
    CbUb.Parent := Form;
    CbUb.Left := ScaleX(12);
    CbUb.Top := Lbl.Top + Lbl.Height + ScaleY(10);
    CbUb.Width := Form.ClientWidth - ScaleX(24);
    CbUb.Height := ScaleY(20);
    CbUb.Caption := 'Also remove Unfinished Business (including its settings)';
    CbUb.Checked := RemoveUb;

    CbUmm := TNewCheckBox.Create(Form);
    CbUmm.Parent := Form;
    CbUmm.Left := ScaleX(12);
    CbUmm.Top := CbUb.Top + CbUb.Height + ScaleY(6);
    CbUmm.Width := Form.ClientWidth - ScaleX(24);
    CbUmm.Height := ScaleY(20);
    CbUmm.Caption := 'Also remove Unity Mod Manager';
    CbUmm.Checked := RemoveUmm;

    OkButton := TNewButton.Create(Form);
    OkButton.Parent := Form;
    OkButton.Caption := 'Uninstall';
    OkButton.ModalResult := mrOk;
    OkButton.Default := True;

    CancelButton := TNewButton.Create(Form);
    CancelButton.Parent := Form;
    CancelButton.Caption := 'Cancel';
    CancelButton.ModalResult := mrCancel;
    CancelButton.Cancel := True;

    W := Form.CalculateButtonWidth([OkButton.Caption, CancelButton.Caption]);
    OkButton.Width := W;
    CancelButton.Width := W;
    OkButton.Height := ScaleY(23);
    CancelButton.Height := ScaleY(23);
    OkButton.Top := CbUmm.Top + CbUmm.Height + ScaleY(18);
    CancelButton.Top := OkButton.Top;
    CancelButton.Left := Form.ClientWidth - ScaleX(12) - W;
    OkButton.Left := CancelButton.Left - ScaleX(6) - W;
    Form.ClientHeight := OkButton.Top + OkButton.Height + ScaleY(12);
    Form.ActiveControl := OkButton;

    Result := Form.ShowModal() = mrOk;
    if Result then begin
      RemoveUb := CbUb.Checked;
      RemoveUmm := CbUmm.Checked;
    end;
  finally
    Form.Free();
  end;
end;

function InitializeUninstall: Boolean;
begin
  Result := True;
  RemoveUb := HasParam('/REMOVEUB');
  RemoveUmm := HasParam('/REMOVEUMM');
  if not UninstallSilent then
    Result := ShowUninstallOptions;
  Log('Uninstall options: remove Unfinished Business = ' + IntToStr(Ord(RemoveUb)) + ', remove Unity Mod Manager = ' + IntToStr(Ord(RemoveUmm)));
end;

procedure RemoveFile(const F: String);
begin
  if not FileExists(F) then begin
    Log('Not there: ' + F);
    Exit;
  end;
  if DeleteFile(F) then Log('Removed ' + F) else Log('COULD NOT remove ' + F);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  G: String;
begin
  if CurUninstallStep <> usUninstall then Exit;
  G := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  if not FileExists(G + '\Solasta.exe') then begin
    Log('There is no Solasta.exe in ' + G + ', so no game files were removed.');
    Exit;
  end;

  RemoveFile(G + '\Mods\SolastaDMMod\SolastaDMMod.dll');
  RemoveFile(G + '\Mods\SolastaDMMod\Info.json');
  RemoveFile(G + '\Mods\SolastaDMMod\install-log.txt');
  if RemoveDir(G + '\Mods\SolastaDMMod') then
    Log('Removed the empty folder ' + G + '\Mods\SolastaDMMod')
  else
    Log('Kept ' + G + '\Mods\SolastaDMMod (it still has other files, such as logs)');

  if RemoveUb then begin
    if DelTree(G + '\Mods\SolastaUnfinishedBusiness', True, True, True) then
      Log('Removed ' + G + '\Mods\SolastaUnfinishedBusiness')
    else
      Log('COULD NOT remove ' + G + '\Mods\SolastaUnfinishedBusiness (or it wasn''t there)');
  end else
    Log('Kept Unfinished Business');

  if RemoveUmm then begin
    RemoveFile(G + '\winhttp.dll');
    RemoveFile(G + '\doorstop_config.ini');
    if DelTree(G + '\Solasta_Data\Managed\UnityModManager', True, True, True) then
      Log('Removed ' + G + '\Solasta_Data\Managed\UnityModManager')
    else
      Log('COULD NOT remove ' + G + '\Solasta_Data\Managed\UnityModManager (or it wasn''t there)');
  end else
    Log('Kept Unity Mod Manager');
end;
