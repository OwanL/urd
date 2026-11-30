; Private per-user trial. Each named release owns only its binaries and shortcuts.
[Setup]
AppId=Urd.{#ReleaseVersion}
AppName=Urd
AppVersion={#ReleaseVersion}
AppPublisher=Urd
DefaultDirName={localappdata}\Programs\Urd\{#ReleaseVersion}
DefaultGroupName=Urd
DisableDirPage=yes
DisableProgramGroupPage=yes
UsePreviousAppDir=no
PrivilegesRequired=lowest
SetupArchitecture=x64
UninstallDisplayIcon={app}\app\urd.ico
SetupIconFile={#Payload}\source\hosting\server\urd.ico
OutputDir={#OutDir}
OutputBaseFilename=Urd-{#ReleaseVersion}-windows-x64-setup
Compression=lzma2/fast
CloseApplications=no
RestartApplications=no

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Icons]
Name: "{userprograms}\Urd\Urd {#ReleaseVersion}"; Filename: "{app}\Start.exe"; WorkingDir: "{app}"; IconFilename: "{app}\app\urd.ico"
Name: "{userdesktop}\Urd {#ReleaseVersion}"; Filename: "{app}\Start.exe"; WorkingDir: "{app}"; IconFilename: "{app}\app\urd.ico"; Tasks: desktopicon

[Files]
Source: "{#Payload}\Start.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Payload}\app\*"; DestDir: "{app}\app"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#Payload}\source\hosting\server\urd.ico"; DestDir: "{app}\app"; Flags: ignoreversion
; Seed the user's source once. Treat deletions as edits, including across uninstall/reinstall.
Source: "{#Payload}\source\*"; DestDir: "{app}\source"; Flags: recursesubdirs createallsubdirs uninsneveruninstall; Check: SeedSource
Source: "{#Payload}\scripts\*"; DestDir: "{app}\scripts"; Flags: recursesubdirs createallsubdirs uninsneveruninstall; Check: SeedSource
Source: "{#Payload}\docs\*"; DestDir: "{app}\docs"; Flags: recursesubdirs createallsubdirs uninsneveruninstall; Check: SeedSource
Source: "{#Payload}\*"; Excludes: "Start.exe"; DestDir: "{app}"; Flags: uninsneveruninstall; Check: SeedSource
; Only the regenerated release Git envelope is seeded; preserve user Git state on uninstall.
Source: "{#Payload}\.git\*"; DestDir: "{app}\.git"; Flags: recursesubdirs createallsubdirs uninsneveruninstall; Check: SeedSource
; Written last. Never reseed a retained copy from a different package with the same version label.
Source: "{#Stamp}"; DestDir: "{app}"; DestName: ".urd-install"; Flags: uninsneveruninstall; Check: SeedSource

[Code]
var
  FreshCopy: Boolean;
  DataLease: TFileStream;

function SeedSource: Boolean;
begin
  Result := FreshCopy;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Root: String;
  Previous: AnsiString;
begin
  Root := ExpandConstant('{app}');
  FreshCopy := not DirExists(Root);
  if RegKeyExists(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\Urd.{#ReleaseVersion}_is1') then
    Result := 'This release of Urd is already installed. Open it from Start or uninstall it first.'
  else if not FreshCopy then begin
    if not LoadStringFromFile(Root + '\.urd-install', Previous) or (Previous <> '{#PackageHash}') then
      Result := 'Setup will not replace this folder. It does not belong to this exact release: ' + Root
    else if FileExists(Root + '\Start.exe') or DirExists(Root + '\app') then
      Result := 'Runtime files still exist in this folder. Setup will not overwrite them: ' + Root;
  end;
end;

function InitializeUninstall: Boolean;
var
  LockPath: String;
begin
  Result := True;
  LockPath := ExpandConstant('{localappdata}\Urd\profile\urd.lock');
  if FileExists(LockPath) then begin
    try
      DataLease := TFileStream.Create(LockPath, fmOpenRead or fmShareExclusive);
    except
      SuppressibleMsgBox('Stop Urd before uninstalling. The shared user profile is in use or inaccessible.', mbError, MB_OK, IDOK);
      Result := False;
    end;
  end;
end;

procedure DeinitializeUninstall;
begin
  if DataLease <> nil then DataLease.Free;
end;
