; Grove Windows Installer (Inno Setup 6)
; Installs:
;   - Desktop App (WPF): {app}\app\Grove.exe (with Desktop & Start Menu shortcuts + app icon)
;   - Terminal CLI / TUI / Daemon: {app}\cli\grove.exe (registered into User PATH)
; Uninstalls:
;   - Stops running grove daemon
;   - Removes Desktop & Start Menu shortcuts
;   - Removes {app}\cli from User PATH

#ifndef MyAppVersion
  #define MyAppVersion "0.0.0-dev"
#endif

#define MyAppName "Grove"
#define MyAppPublisher "Grove"
#define MyAppExeName "Grove.exe"
#define MyCliExeName "grove.exe"

[Setup]
AppId={{8D4F6E2A-9B31-4C5E-A2E1-7F9C3B4D1E60}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..\dist\installer
OutputBaseFilename=GroveSetup-{#MyAppVersion}
SetupIconFile=..\src\Grove\Assets\grove.ico
UninstallDisplayIcon={app}\app\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
ChangesEnvironment=yes
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "바탕화면 바로가기 만들기 (Grove 데스크탑 앱)"; GroupDescription: "추가 옵션:"
Name: "addtopath"; Description: "터미널에서 grove 명령어 사용 (사용자 PATH 환경변수 등록)"; GroupDescription: "추가 옵션:"

[Files]
; Desktop WPF App
Source: "..\dist\publish\app\*"; DestDir: "{app}\app"; Flags: ignoreversion recursesubdirs createallsubdirs
; CLI / TUI / Daemon
Source: "..\dist\publish\cli\*"; DestDir: "{app}\cli"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\app\{#MyAppExeName}"; IconFilename: "{app}\app\{#MyAppExeName}"; WorkingDir: "{app}\app"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\app\{#MyAppExeName}"; IconFilename: "{app}\app\{#MyAppExeName}"; WorkingDir: "{app}\app"; Tasks: desktopicon

[Run]
Filename: "{app}\app\{#MyAppExeName}"; Description: "{#MyAppName} 실행"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\cli\{#MyCliExeName}"; Parameters: "--daemon stop"; Flags: runhidden skipifdoesntexist; RunOnceId: "StopGroveDaemon"

[Code]
const
  EnvironmentKey = 'Environment';

function TrimSemicolons(const S: string): string;
var
  Res: string;
begin
  Res := Trim(S);
  while (Length(Res) > 0) and (Res[1] = ';') do
    Delete(Res, 1, 1);
  while (Length(Res) > 0) and (Res[Length(Res)] = ';') do
    Delete(Res, Length(Res), 1);
  Result := Res;
end;

function NormalizeDir(const S: string): string;
begin
  Result := LowerCase(RemoveBackslashUnlessRoot(Trim(S)));
end;

procedure EnvAddPath(const PathToAdd: string);
var
  CurrentPath, Entry, NormTarget, Rest: string;
  P: Integer;
begin
  if not RegQueryStringValue(HKEY_CURRENT_USER, EnvironmentKey, 'Path', CurrentPath) then
    CurrentPath := '';

  NormTarget := NormalizeDir(PathToAdd);
  Rest := CurrentPath;
  while Length(Rest) > 0 do
  begin
    P := Pos(';', Rest);
    if P > 0 then
    begin
      Entry := Copy(Rest, 1, P - 1);
      Delete(Rest, 1, P);
    end
    else
    begin
      Entry := Rest;
      Rest := '';
    end;

    if NormalizeDir(Entry) = NormTarget then
      Exit; // Already present
  end;

  CurrentPath := TrimSemicolons(CurrentPath);
  if Length(CurrentPath) > 0 then
    CurrentPath := CurrentPath + ';' + PathToAdd
  else
    CurrentPath := PathToAdd;

  RegWriteExpandStringValue(HKEY_CURRENT_USER, EnvironmentKey, 'Path', CurrentPath);
end;

procedure EnvRemovePath(const PathToRemove: string);
var
  CurrentPath, NewPath, Entry, NormTarget, Rest: string;
  P: Integer;
  Changed: Boolean;
begin
  if not RegQueryStringValue(HKEY_CURRENT_USER, EnvironmentKey, 'Path', CurrentPath) then
    Exit;

  NormTarget := NormalizeDir(PathToRemove);
  NewPath := '';
  Rest := CurrentPath;
  Changed := False;

  while Length(Rest) > 0 do
  begin
    P := Pos(';', Rest);
    if P > 0 then
    begin
      Entry := Copy(Rest, 1, P - 1);
      Delete(Rest, 1, P);
    end
    else
    begin
      Entry := Rest;
      Rest := '';
    end;

    if NormalizeDir(Entry) = NormTarget then
    begin
      Changed := True;
    end
    else if Length(Trim(Entry)) > 0 then
    begin
      if Length(NewPath) > 0 then
        NewPath := NewPath + ';' + Entry
      else
        NewPath := Entry;
    end;
  end;

  if Changed then
    RegWriteExpandStringValue(HKEY_CURRENT_USER, EnvironmentKey, 'Path', NewPath);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('addtopath') then
  begin
    EnvAddPath(ExpandConstant('{app}\cli'));
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    EnvRemovePath(ExpandConstant('{app}\cli'));
  end;
end;
