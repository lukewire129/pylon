; Pylon All-in-One Installer (Inno Setup 6)
; Runs the independent Velopack installers for Pylon Desktop App (win-app)
; and Pylon CLI (win-cli) in sequence so that:
;   - Installing via All-in-One produces the exact same on-disk layout, PATH,
;     Uninstall entries, and Velopack auto-updaters as installing each one separately.
;   - Installing CLI first then App, or App first then CLI, never conflicts.

#ifndef MyAppVersion
  #define MyAppVersion "0.0.0-dev"
#endif

#ifndef AppSetupPath
  #define AppSetupPath "..\dist\releases\app\Pylon-win-app-Setup.exe"
#endif

#ifndef CliSetupPath
  #define CliSetupPath "..\dist\releases\cli\PylonCli-win-cli-Setup.exe"
#endif

#ifndef OutputDirPath
  #define OutputDirPath "..\dist\allinone"
#endif

[Setup]
AppName=Pylon All-in-One
AppVersion={#MyAppVersion}
AppPublisher=Pylon
PrivilegesRequired=lowest
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=no
CreateAppDir=no
Uninstallable=no
CreateUninstallRegKey=no
OutputDir={#OutputDirPath}
OutputBaseFilename=Pylon-AllInOne-Setup-{#MyAppVersion}
SetupIconFile=..\src\Pylon\Assets\pylon.ico
Compression=lzma2/fast
SolidCompression=no
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Types]
Name: "full"; Description: "전체 설치 (데스크톱 앱 + CLI)"
Name: "custom"; Description: "사용자 선택 설치"; Flags: iscustom

[Components]
Name: "cli"; Description: "Pylon CLI / TUI (터미널 명령어 + 사용자 PATH 등록)"; Types: full custom
Name: "app"; Description: "Pylon 데스크톱 앱 (WPF 워크벤치)"; Types: full custom

[Files]
Source: "{#CliSetupPath}"; DestDir: "{tmp}"; Flags: deleteafterinstall; Components: cli
Source: "{#AppSetupPath}"; DestDir: "{tmp}"; Flags: deleteafterinstall; Components: app

[Run]
Filename: "{tmp}\PylonCli-win-cli-Setup.exe"; Parameters: "--silent"; StatusMsg: "Pylon CLI 설치 중..."; Flags: waituntilterminated; Components: cli
Filename: "{tmp}\Pylon-win-app-Setup.exe"; Parameters: "--silent"; StatusMsg: "Pylon 데스크톱 앱 설치 중..."; Flags: waituntilterminated; Components: app
Filename: "{localappdata}\Pylon\current\Pylon.exe"; Description: "Pylon 데스크톱 앱 실행"; Flags: nowait postinstall skipifsilent skipifdoesntexist; Components: app
