; LanGit 安装程序脚本（Inno Setup 6）。
; 同一份脚本用 ISCC 的 /DMyTarget=server|client 编译出两个独立安装包：
;   LanGit-Server-Setup-<版本>.exe  只含服务器端（Server + Agent）
;   LanGit-Client-Setup-<版本>.exe  只含客户端（Studio）
; 拆包是为了让程序内更新只下载对应组件，而不是每次都把客户端+服务端整包下载一遍。
; 两个包装到同一目录、共用同一个 AppId：可以互相追加组件，卸载信息只有一份。
; 编译入口：installer\build.ps1；直接编译前需先生成 ..\dist 下的发布产物。
; 运行日志写入 {app}\logs（Server/Studio 每次启动新建 .txt，超过 7 天自动清理）。
; 该目录不随卸载删除，便于升级后回溯上一次运行的问题。

#ifndef MyAppVersion
  #define MyAppVersion "0.4.1"
#endif

; 安装目标：server = 服务器端（Server + Agent），client = 客户端（Studio）。
#ifndef MyTarget
  #define MyTarget "server"
#endif

#define MyAppName "LanGit"
#define MyAppPublisher "LanGit"
#define MyAppURL "https://github.com/AdonisZeng/LanGit"

#if MyTarget == "server"
  #define MySetupBaseName "LanGit-Server-Setup-" + MyAppVersion
  #define MyAppDisplayName "LanGit 服务器端"
  #define MyMainExe "LanGit.Server.exe"
  #define MyRunDescription "启动 LanGit 服务器端（首次运行进入配置向导）"
#else
  #define MySetupBaseName "LanGit-Client-Setup-" + MyAppVersion
  #define MyAppDisplayName "LanGit 客户端"
  #define MyMainExe "LanGit.Studio.exe"
  #define MyRunDescription "启动 LanGit 客户端"
#endif

[Setup]
; AppId 与旧的整合安装包保持一致：升级时覆盖同一安装位置，不会留下第二份卸载信息。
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
; 每个包只装一个组件，不再有组件选择页；服务器端仍需管理员权限。
; 不定义 [Components]：旧客户端仍会传 /COMPONENTS=server|client，未定义组件时该参数被忽略；
; 一旦定义了组件，传入值与组件名不匹配会导致一个文件都不装。
PrivilegesRequired=admin
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
OutputDir=..\dist\installer
OutputBaseFilename={#MySetupBaseName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\ico\LanGit.ico
CloseApplications=yes
RestartApplications=no

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："; Flags: unchecked

[Dirs]
; 程序目录下的 logs 需要在提权上下文创建，保证首次运行即可写。
Name: "{app}\logs"; Permissions: users-modify; Flags: uninsneveruninstall

[Files]
#if MyTarget == "server"
Source: "..\dist\LanGit-Server\LanGit.Server.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\dist\LanGit-Server\LanGit.Agent.exe"; DestDir: "{app}"; Flags: ignoreversion
#else
Source: "..\dist\LanGit-Studio\LanGit.Studio.exe"; DestDir: "{app}"; Flags: ignoreversion
; 客户端零依赖：随包携带 MinGit（git.exe 与 ssh.exe），目标机无需预装 Git/OpenSSH。
Source: "..\dist\LanGit-Studio\mingit\*"; DestDir: "{app}\mingit"; Flags: ignoreversion recursesubdirs createallsubdirs
#endif

[Icons]
Name: "{group}\{#MyAppDisplayName}"; Filename: "{app}\{#MyMainExe}"
Name: "{group}\卸载 LanGit"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppDisplayName}"; Filename: "{app}\{#MyMainExe}"; Tasks: desktopicon

[Run]
#if MyTarget == "server"
Filename: "{app}\{#MyMainExe}"; Description: "{#MyRunDescription}"; Flags: nowait postinstall skipifsilent
#else
Filename: "{app}\{#MyMainExe}"; Description: "{#MyRunDescription}"; Flags: nowait postinstall skipifsilent runasoriginaluser
#endif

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
