; LanGit 安装程序脚本（Inno Setup 6）。
; 在“选择组件”页可安装服务器端、客户端或两者。
; 编译入口：installer\build.ps1；直接编译前需先生成 ..\dist 下的发布产物。
; 运行日志写入 {app}\logs（Server/Studio 每次启动新建 .txt，超过 7 天自动清理）。
; 该目录不随卸载删除，便于升级后回溯上一次运行的问题。

#ifndef MyAppVersion
  #define MyAppVersion "0.2.0"
#endif

#define MyAppName "LanGit"
#define MyAppPublisher "LanGit"
#define MyAppURL "https://github.com/AdonisZeng/LanGit"

[Setup]
AppId={{7E1C0B7E-2F5A-4C8B-9E63-3D4A9F2B6C11}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
DefaultDirName={autopf}\LanGit
DefaultGroupName=LanGit
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
OutputDir=..\dist\installer
OutputBaseFilename=LanGit-Setup-{#MyAppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\ico\LanGit.ico
CloseApplications=yes
RestartApplications=no

[Types]
Name: "full"; Description: "完整安装（服务器端 + 客户端）"
Name: "server"; Description: "仅服务器端"
Name: "client"; Description: "仅客户端"
Name: "custom"; Description: "自定义安装"; Flags: iscustom

[Components]
Name: "server"; Description: "LanGit 服务器端（Server + Agent，需要管理员权限）"; Types: full server
Name: "client"; Description: "LanGit 客户端（Studio，开发者使用）"; Types: full client

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："; Flags: unchecked

[Dirs]
; 程序目录下的 logs 需要在提权上下文创建，保证首次运行即可写。
Name: "{app}\logs"; Permissions: users-modify; Flags: uninsneveruninstall

[Files]
Source: "..\dist\LanGit-Server\LanGit.Server.exe"; DestDir: "{app}"; Components: server; Flags: ignoreversion
Source: "..\dist\LanGit-Server\LanGit.Agent.exe"; DestDir: "{app}"; Components: server; Flags: ignoreversion
Source: "..\dist\LanGit-Studio\LanGit.Studio.exe"; DestDir: "{app}"; Components: client; Flags: ignoreversion

[Icons]
Name: "{group}\LanGit 服务器端"; Filename: "{app}\LanGit.Server.exe"; Components: server
Name: "{group}\LanGit 客户端"; Filename: "{app}\LanGit.Studio.exe"; Components: client
Name: "{group}\卸载 LanGit"; Filename: "{uninstallexe}"
Name: "{autodesktop}\LanGit 服务器端"; Filename: "{app}\LanGit.Server.exe"; Components: server; Tasks: desktopicon
Name: "{autodesktop}\LanGit 客户端"; Filename: "{app}\LanGit.Studio.exe"; Components: client; Tasks: desktopicon

[Run]
Filename: "{app}\LanGit.Server.exe"; Description: "启动 LanGit 服务器端（首次运行进入配置向导）"; Components: server; Flags: nowait postinstall skipifsilent
Filename: "{app}\LanGit.Studio.exe"; Description: "启动 LanGit 客户端"; Components: client; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
function InitializeUninstall(): Boolean;
var
  DataDir: String;
  LogDir: String;
begin
  DataDir := ExpandConstant('{commonappdata}') + '\LanGit';
  LogDir := ExpandConstant('{app}') + '\logs';
  Result := True;
  if MsgBox('卸载只删除程序文件，不会删除仓库、配置和审计数据（' + DataDir + '）。' + #13#10 +
           '程序运行日志目录（' + LogDir + '）也会保留。' + #13#10 + #13#10 + '是否继续卸载？', mbConfirmation, MB_YESNO) = IDNO then
  begin
    Result := False;
  end;
end;
