#define MyAppName "归序"
#ifndef MyAppVersion
#define MyAppVersion "2.0.0"
#endif
#ifndef StagingDir
#define StagingDir "..\..\release\v2.0.0\归序-2.0-便携版"
#endif
#ifndef OutputDirPath
#define OutputDirPath "..\..\release\v2.0.0"
#endif
#ifndef OutputBaseName
#define OutputBaseName "Guixu-2.0-Setup-win-x64"
#endif
#define MyAppExe "Guixu.App.exe"
#define MyAgentExe "Guixu.Agent.exe"
#define MyAppAumid "Guixu.Workstation"

[Setup]
AppId=GuiXu.Workstation.V2
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppName}
DefaultDirName={localappdata}\Programs\{#MyAppName}2
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
WizardStyle=modern
SetupIconFile=..\..\assets\guixu.ico
UninstallDisplayIcon={app}\{#MyAppExe}
OutputDir={#OutputDirPath}
OutputBaseFilename={#OutputBaseName}
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
#ifdef SignCommand
SignTool=guixu $f
SignedUninstaller=yes
#endif

[Languages]
Name: "default"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加选项："
Name: "autostart"; Description: "开机在后台启动归序服务（不弹出主窗口）"; GroupDescription: "附加选项："; Flags: unchecked
Name: "contextmenu"; Description: "在文件夹右键菜单中添加“用归序打开”"; GroupDescription: "附加选项："; Flags: unchecked

[Files]
Source: "{#StagingDir}\*"; DestDir: "{app}"; Excludes: "便携模式.flag"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
; 开始菜单快捷方式写入 System.AppUserModel.ID = Guixu.Workstation，确保 Windows 11 可显示带“撤销”按钮的系统通知
Name: "{group}\归序"; Filename: "{app}\{#MyAppExe}"; WorkingDir: "{app}"; AppUserModelID: "{#MyAppAumid}"
Name: "{autodesktop}\归序"; Filename: "{app}\{#MyAppExe}"; WorkingDir: "{app}"; AppUserModelID: "{#MyAppAumid}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Guixu2"; ValueData: """{app}\{#MyAgentExe}"""; Flags: uninsdeletevalue; Tasks: autostart
Root: HKCU; Subkey: "Software\Classes\Directory\shell\GuixuOpen"; ValueType: string; ValueName: ""; ValueData: "用归序打开"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\GuixuOpen"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExe}"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\shell\GuixuOpen\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExe}"" --open ""%1\."""; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\GuixuOpen"; ValueType: string; ValueName: ""; ValueData: "用归序打开"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\GuixuOpen"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExe}"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Directory\Background\shell\GuixuOpen\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExe}"" --open ""%V\."""; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Drive\shell\GuixuOpen"; ValueType: string; ValueName: ""; ValueData: "用归序打开"; Flags: uninsdeletekey; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Drive\shell\GuixuOpen"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExe}"; Tasks: contextmenu
Root: HKCU; Subkey: "Software\Classes\Drive\shell\GuixuOpen\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExe}"" --open ""%1\."""; Tasks: contextmenu

[Run]
Filename: "{app}\{#MyAgentExe}"; Parameters: "--stop"; Flags: runhidden; StatusMsg: "正在停止旧版后台服务..."
Filename: "{app}\{#MyAppExe}"; Description: "启动归序 2.0"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\{#MyAgentExe}"; Parameters: "--stop"; Flags: runhidden
