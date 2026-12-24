#ifndef BuildVersion
  #error BuildVersion is required
#endif
#ifndef Payload
  #error Payload is required
#endif
#ifndef OutputFolder
  #error OutputFolder is required
#endif
#ifndef ProductId
  #define ProductId "MacDrawer.Desktop"
#endif
#ifndef ProductName
  #define ProductName "MacDrawer"
#endif

[Setup]
AppId={#ProductId}
AppName={#ProductName}
AppVersion={#BuildVersion}
AppPublisher=MacDrawer
DefaultDirName={localappdata}\Programs\{#ProductName}
DefaultGroupName={#ProductName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.19041
AppMutex=Local\MacDrawer.Desktop.v1
SetupMutex=Local\MacDrawer.Setup.v1
CloseApplications=no
RestartApplications=no
UninstallDisplayIcon={app}\versions\{#BuildVersion}\MacDrawer.exe
SetupIconFile=..\Assets\Brand\MacDrawer.ico
OutputDir={#OutputFolder}
OutputBaseFilename=MacDrawer-{#BuildVersion}-win-x64-Setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
LanguageDetectionMethod=uilanguage
ShowLanguageDialog=yes
UsePreviousLanguage=no
VersionInfoVersion={#BuildVersion}
VersionInfoCompany=MacDrawer
VersionInfoDescription=MacDrawer Windows 安装程序

[Languages]
Name: "zhcn"; MessagesFile: "ChineseSimplified.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
en.DesktopShortcut=Create a desktop shortcut (opens Settings)
zhcn.DesktopShortcut=创建桌面快捷方式（打开设置）
en.StartOnSignIn=Start MacDrawer when I sign in
zhcn.StartOnSignIn=登录 Windows 时自动启动 MacDrawer
en.LaunchApp=Start MacDrawer
zhcn.LaunchApp=启动 MacDrawer

[Tasks]
Name: "desktopicon"; Description: "{cm:DesktopShortcut}"
Name: "startup"; Description: "{cm:StartOnSignIn}"; Flags: unchecked

[Files]
Source: "{#Payload}\*"; DestDir: "{app}\versions\{#BuildVersion}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{userprograms}\{#ProductName}"; Filename: "{app}\versions\{#BuildVersion}\MacDrawer.exe"; AppUserModelID: "MacDrawer.Desktop"; Comment: "MacDrawer 桌面抽屉"
Name: "{userdesktop}\{#ProductName}"; Filename: "{app}\versions\{#BuildVersion}\MacDrawer.exe"; Parameters: "--settings"; AppUserModelID: "MacDrawer.Desktop"; Comment: "打开 MacDrawer 设置"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "MacDrawer"; ValueData: """{app}\versions\{#BuildVersion}\MacDrawer.exe"" --background"; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\versions\{#BuildVersion}\MacDrawer.exe"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep = ssInstall then begin
    Exec('powershell.exe', '-NoProfile -WindowStyle Hidden -Command "Stop-Process -Name MacDrawer -Force -ErrorAction SilentlyContinue"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
begin
  if CurUninstallStep = usUninstall then begin
    Exec('powershell.exe', '-NoProfile -WindowStyle Hidden -Command "Stop-Process -Name MacDrawer -Force -ErrorAction SilentlyContinue"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  end;
end;
