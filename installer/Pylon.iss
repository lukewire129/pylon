; Pylon Windows Installer (Inno Setup 6)
; Installs:
;   - Desktop App (WPF): {app}\app\Pylon.exe (with Desktop & Start Menu shortcuts + app icon)
;   - Terminal CLI / TUI / Daemon: {app}\cli\pylon.exe (registered into User PATH)
; Before installing:
;   - Stops the pylon daemon and asks to close every other running Pylon (any build, any folder)
;   - Warns when ~/.pylon/state.json is in a format this version cannot read
;   - Backs up ~/.pylon/state.json as state.json.bak-<old>-to-<new> (keeps the newest 5)
; After installing:
;   - Runs "pylon doctor" and offers to open its report when it finds a problem
; Uninstalls:
;   - Stops running pylon daemon
;   - Removes Desktop & Start Menu shortcuts
;   - Removes {app}\cli from User PATH
;   - Asks whether to also delete ~/.pylon (state, chats, contexts, worktrees under works\);
;     if yes, first removes the agent hooks and skills that point into it. Default is to keep it.

#ifndef MyAppVersion
  #define MyAppVersion "0.0.0-dev"
#endif

#define MyAppName "Pylon"
#define MyAppPublisher "Pylon"
#define MyAppExeName "Pylon.exe"
#define MyCliExeName "pylon.exe"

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
OutputBaseFilename=PylonSetup-{#MyAppVersion}
SetupIconFile=..\src\Pylon\Assets\pylon.ico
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
Name: "desktopicon"; Description: "바탕화면 바로가기 만들기 (Pylon 데스크탑 앱)"; GroupDescription: "추가 옵션:"
Name: "addtopath"; Description: "터미널에서 pylon 명령어 사용 (사용자 PATH 환경변수 등록)"; GroupDescription: "추가 옵션:"
Name: "installagents"; Description: "설치된 에이전트(Claude/Codex/Antigravity)에 Pylon 훅과 스킬 함께 설치"; GroupDescription: "추가 옵션:"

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
Filename: "{app}\cli\{#MyCliExeName}"; Parameters: "--daemon stop"; Flags: runhidden skipifdoesntexist; RunOnceId: "StopPylonDaemon"

[Code]
const
  EnvironmentKey = 'Environment';
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{8D4F6E2A-9B31-4C5E-A2E1-7F9C3B4D1E60}_is1';
  StateBackupsToKeep = 5;

function PylonHome: string;
begin
  Result := ExpandConstant('{%USERPROFILE}\.pylon');
end;

function InstalledVersion: string;
begin
  if not RegQueryStringValue(HKEY_CURRENT_USER, UninstallKey, 'DisplayVersion', Result) then
    if not RegQueryStringValue(HKEY_LOCAL_MACHINE, UninstallKey, 'DisplayVersion', Result) then
      Result := 'none';
end;

{ Every running pylon.exe / Pylon.exe (app, TUI, daemon), wherever it was started from:
  development builds outside the install folder also rewrite ~/.pylon/state.json. }
function RunningPylonProcesses(var Pids: TArrayOfString): string;
var
  Locator, Service, Items, Item: Variant;
  I: Integer;
  ExePath: string;
begin
  Result := '';
  SetArrayLength(Pids, 0);
  try
    Locator := CreateOleObject('WbemScripting.SWbemLocator');
    Service := Locator.ConnectServer('.', 'root\CIMV2');
    Items := Service.ExecQuery('SELECT ProcessId, ExecutablePath FROM Win32_Process WHERE Name = ''pylon.exe''');
    for I := 0 to Items.Count - 1 do
    begin
      Item := Items.ItemIndex(I);
      SetArrayLength(Pids, GetArrayLength(Pids) + 1);
      Pids[GetArrayLength(Pids) - 1] := IntToStr(Item.ProcessId);
      ExePath := '(경로 확인 불가)';
      if not VarIsNull(Item.ExecutablePath) then
        ExePath := Item.ExecutablePath;
      Result := Result + '  pid ' + IntToStr(Item.ProcessId) + '  ' + ExePath + #13#10;
    end;
  except
    Log('Could not list running Pylon processes: ' + GetExceptionMessage);
  end;
end;

procedure StopPylonDaemon;
var
  ResultCode: Integer;
begin
  if FileExists(ExpandConstant('{app}\cli\pylon.exe')) then
    Exec(ExpandConstant('{app}\cli\pylon.exe'), '--daemon stop', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

{ Empty when no Pylon is left running, otherwise the reason setup stops. }
function CloseRunningPylon: string;
var
  Pids: TArrayOfString;
  List: string;
  I, Answer, ResultCode: Integer;
begin
  Result := '';
  StopPylonDaemon;
  while True do
  begin
    List := RunningPylonProcesses(Pids);
    if GetArrayLength(Pids) = 0 then
      Exit;

    Answer := SuppressibleMsgBox(
      'Pylon가 실행 중입니다. 설치하려면 모두 종료해야 합니다.' + #13#10 +
      '(옛 빌드가 남아 있으면 저장 파일을 자기 형식으로 덮어씁니다)' + #13#10#13#10 +
      List + #13#10 +
      '예: 지금 모두 종료하고 계속' + #13#10 +
      '아니요: 직접 닫은 뒤 다시 확인' + #13#10 +
      '취소: 설치 중단',
      mbConfirmation, MB_YESNOCANCEL, IDYES);

    if Answer = IDCANCEL then
    begin
      Result := 'Pylon가 실행 중이라 설치를 중단했습니다.';
      Exit;
    end;

    if Answer = IDYES then
      for I := 0 to GetArrayLength(Pids) - 1 do
        Exec(ExpandConstant('{sys}\taskkill.exe'), '/PID ' + Pids[I] + ' /T /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;

{ Same rule as "pylon doctor": "tickets" without "works" is the layout from before the work
  rename, which this version no longer reads. }
function ConfirmStateFormat: string;
var
  Content: AnsiString;
begin
  Result := '';
  if not LoadStringFromFile(PylonHome + '\state.json', Content) then
    Exit;
  if (Pos('"tickets"', Content) > 0) and (Pos('"works"', Content) = 0) then
    if SuppressibleMsgBox(
      '기존 데이터(' + PylonHome + '\state.json)가 작업 이름 변경 전 형식입니다.' + #13#10 +
      '이 버전은 그 형식의 작업 목록을 읽지 못합니다. 설치 전에 백업은 만들어 둡니다.' + #13#10#13#10 +
      '그래도 설치할까요?',
      mbError, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDNO then
      Result := '기존 데이터 형식 때문에 설치를 중단했습니다.';
end;

procedure PruneStateBackups;
var
  Rec: TFindRec;
  Names: TArrayOfString;
  Highs, Lows: array of Cardinal;
  Count, I, Oldest: Integer;
begin
  Count := 0;
  if FindFirst(PylonHome + '\state.json.bak-*-to-*', Rec) then
  try
    repeat
      SetArrayLength(Names, Count + 1);
      SetArrayLength(Highs, Count + 1);
      SetArrayLength(Lows, Count + 1);
      Names[Count] := Rec.Name;
      Highs[Count] := Rec.LastWriteTime.dwHighDateTime;
      Lows[Count] := Rec.LastWriteTime.dwLowDateTime;
      Count := Count + 1;
    until not FindNext(Rec);
  finally
    FindClose(Rec);
  end;

  while Count > StateBackupsToKeep do
  begin
    Oldest := -1;
    for I := 0 to GetArrayLength(Names) - 1 do
      if Names[I] <> '' then
        if (Oldest < 0) or (Highs[I] < Highs[Oldest]) or ((Highs[I] = Highs[Oldest]) and (Lows[I] < Lows[Oldest])) then
          Oldest := I;
    DeleteFile(PylonHome + '\' + Names[Oldest]);
    Names[Oldest] := '';
    Count := Count - 1;
  end;
end;

procedure BackupState;
var
  Source, Target: string;
begin
  Source := PylonHome + '\state.json';
  if not FileExists(Source) then
    Exit;
  Target := Source + '.bak-' + InstalledVersion + '-to-{#MyAppVersion}';
  if FileCopy(Source, Target, False) then
    PruneStateBackups
  else
    Log('Could not back up ' + Source);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := CloseRunningPylon;
  if Result = '' then
    Result := ConfirmStateFormat;
  if Result = '' then
    BackupState;
end;

{ "pylon doctor" exits 2 for problems and 1 for warnings only (e.g. a hook script the app
  rewrites on its first start), so only problems interrupt setup. }
procedure RunDoctor;
var
  Report: string;
  ResultCode, Ignored: Integer;
begin
  Report := PylonHome + '\doctor-report.txt';
  if not Exec(ExpandConstant('{app}\cli\pylon.exe'), 'doctor --report "' + Report + '"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Exit;
  if (ResultCode >= 2) and FileExists(Report) then
    if SuppressibleMsgBox(
      '설치 후 점검(pylon doctor)에서 문제가 발견되었습니다.' + #13#10 + '점검 결과를 열어 볼까요?',
      mbError, MB_YESNO, IDNO) = IDYES then
      ShellExec('open', ExpandConstant('{win}\notepad.exe'), '"' + Report + '"', '', SW_SHOWNORMAL, ewNoWait, Ignored);
end;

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
var
  ResultCode: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    if WizardIsTaskSelected('addtopath') then
      EnvAddPath(ExpandConstant('{app}\cli'));
    { Hooks and skills go in before the doctor looks for them; [Run] entries only run after this step. }
    if WizardIsTaskSelected('installagents') then
    begin
      WizardForm.StatusLabel.Caption := '에이전트 훅과 스킬 설치 중...';
      Exec(ExpandConstant('{app}\cli\{#MyCliExeName}'), 'install all', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    end;
    RunDoctor;
  end;
end;

var
  DeletePylonData: Boolean;

{ Silent uninstalls answer "No": user data is never deleted without someone saying so. }
function InitializeUninstall: Boolean;
begin
  Result := True;
  if not DirExists(PylonHome) then
    Exit;
  DeletePylonData := SuppressibleMsgBox(
    'Pylon 사용자 데이터(' + PylonHome + ')도 함께 삭제할까요?' + #13#10#13#10 +
    '저장 파일, 대화 기록, 컨텍스트, 플러그인과 works 폴더의 작업트리가 모두 사라집니다.' + #13#10 +
    '커밋하지 않은 변경이 있는 작업트리는 복구할 수 없습니다.' + #13#10 +
    '에이전트(Claude·Codex 등)에 등록된 Pylon 훅과 스킬도 함께 제거합니다.' + #13#10#13#10 +
    '예: 데이터까지 모두 삭제' + #13#10 +
    '아니요: 프로그램만 삭제하고 데이터는 남김',
    mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if (CurUninstallStep = usUninstall) and DeletePylonData then
  begin
    { The hooks live in the agents' own settings and point into ~/.pylon; take them out while pylon.exe still exists. }
    StopPylonDaemon;
    Exec(ExpandConstant('{app}\cli\pylon.exe'), 'uninstall all', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;

  if CurUninstallStep = usPostUninstall then
  begin
    EnvRemovePath(ExpandConstant('{app}\cli'));
    if DeletePylonData and not DelTree(PylonHome, True, True, True) then
      Log('Could not fully delete ' + PylonHome);
  end;
end;
