# LanGit

https://github.com/AdonisZeng/LanGit.git

## 构建、打包与发布流程（强制）

本项目所有对外版本必须按本流程产出。设计基线见 `doc/Design.md`，安装脚本见 `installer/LanGit.iss` 与 `installer/build.ps1`。

### 1. 交付形态

- 对外发布**两个独立安装程序**，分别对应两个组件：
  - `LanGit-Server-Setup-<版本>.exe`：只含服务器端；
  - `LanGit-Client-Setup-<版本>.exe`：只含客户端。
- 拆包原因：程序内更新只下载自己那一半，不再每次升级都下载完整的客户端+服务端（整包约 126 MB，拆后服务器端约 84 MB；客户端还包含内置 MinGit，体积随版本略有增加）。
- 两个包由同一份 `installer/LanGit.iss` 以 `/DMyTarget=server|client` 条件编译产出，装到同一目录、共用同一个 AppId：可以先装一个再追加另一个，卸载信息只有一份。
- 安装程序不再有“完整安装 / 仅服务器端 / 仅客户端 / 自定义”组件选择页；装哪个组件就运行哪个包。
- 服务器端组件 = `LanGit.Server.exe` + `LanGit.Agent.exe`，两者必须位于同一目录，禁止拆开发布。
- 客户端组件 = `LanGit.Studio.exe` + 内置 MinGit（`mingit\cmd\git.exe`、`mingit\usr\bin\ssh.exe`），自包含，目标机不需要 .NET、Git、OpenSSH Client。
- `LanGit.Core`、`LanGit.Shared` 是库，不单独发布。
- 两个包都设为 `PrivilegesRequired=admin`，装客户端也会弹 UAC（与拆分前行为一致，避免同 AppId 下权限混用）。
- 安装器只部署程序与快捷方式；`lanssh` 账户、ACL、`sshd`、防火墙、管理员账号由 Server 首次配置向导完成。

### 2. 版本规则

- 版本号使用 `MAJOR.MINOR.PATCH`，Git tag 使用 `v<版本>`，例如 `v0.1.0`。
- 同一次发布中以下四项必须完全一致：
  1. Git tag；
  2. `build.ps1 -Version`；
  3. 两个安装包文件名里的 `<版本>`（`LanGit-Server-Setup-<版本>.exe`、`LanGit-Client-Setup-<版本>.exe`）；
  4. GitHub Release 标题。
- 版本号定义在三处，升级时必须同时改：
  1. `Directory.Build.props` 的 `<Version>`（Server/Agent/Studio 共用，`AppVersion.Current` 读取入口程序集版本）；
  2. `installer/build.ps1` 的 `-Version` 默认值；
  3. `installer/LanGit.iss` 的 `MyAppVersion` 默认值。
- 提交前必须确认这三处真的进了暂存区：`git diff --cached -- <文件>` 能看到新版本号。
- **长度相同的版本号改动可能被编辑工具的 mtime 保留坑掉**：`0.1.0` → `0.2.0` 这类改动不改变文件字节数，若编辑工具保留了原 mtime（DSH 的 `ops_edit_file` 即如此），Git 会因 stat 缓存判定文件未变而静默跳过 `git add`。
  - 症状：`git status` 干净、`git ls-files -s` 与 `git rev-parse HEAD:<文件>` 一致，但 `git hash-object <文件>` 与之不同。
  - 后果：只提交了 `.iss` 而漏掉前两处时，安装包文件名是 `0.2.0`，但两个 exe 内部版本仍是 `0.1.0`，程序内更新会误判「已是最新」。
  - 处置：`touch <文件>` 刷新 mtime 后重新 `git add`；或 `git update-index --really-refresh` 强制重算。发布前用 `(Get-Item <exe>).VersionInfo.FileVersion` 复核产物版本。
- 数据库迁移只向前；回滚依赖升级前备份，不依赖反向迁移。

### 3. 开发机前置

- Windows 10/11 x64。
- .NET 10 SDK。
- Inno Setup 6：`winget install JRSoftware.InnoSetup`。
- 正式签名另需 Windows SDK 的 `signtool.exe` 与代码签名证书。
- 目标服务器需 Git for Windows 2.35.2+ 与 OpenSSH Server；目标客户端无前置依赖。

### 4. 编译检查

```powershell
dotnet build .\LanGit.slnx -c Release
```

必须 0 error。改动 Server/Agent/Studio 后，发布前在具备 Git 与 OpenSSH 的测试机完成一次冒烟：启动 Server、启动 Studio、登录、建仓、克隆、提交、推送。

### 5. 发布与打包

不签名（仅限内网测试）：

```powershell
pwsh .\installer\build.ps1 -Version 0.1.0
```

正式发布（签名）：

```powershell
# 1) 只发布 exe，不打包
pwsh .\installer\build.ps1 -Version 0.1.0 -SkipInstaller

# 2) 先签三个 exe，保证安装包内是已签名文件（在 Developer Command Prompt 执行）
signtool sign /fd SHA256 /td SHA256 /tr http://timestamp.digicert.com /a .\dist\LanGit-Server\LanGit.Server.exe
signtool sign /fd SHA256 /td SHA256 /tr http://timestamp.digicert.com /a .\dist\LanGit-Server\LanGit.Agent.exe
signtool sign /fd SHA256 /td SHA256 /tr http://timestamp.digicert.com /a .\dist\LanGit-Studio\LanGit.Studio.exe

# 3) 用已签名的 exe 重新打包
pwsh .\installer\build.ps1 -Version 0.1.0 -SkipPublish

# 4) 签安装包
signtool sign /fd SHA256 /td SHA256 /tr http://timestamp.digicert.com /a .\dist\installer\LanGit-Server-Setup-0.1.0.exe
signtool sign /fd SHA256 /td SHA256 /tr http://timestamp.digicert.com /a .\dist\installer\LanGit-Client-Setup-0.1.0.exe

# 5) 签名后重算校验和（签名会改变文件哈希）
$lines = foreach ($name in 'LanGit-Server-Setup-0.1.0.exe', 'LanGit-Client-Setup-0.1.0.exe') {
    $setup = Get-Item (Join-Path .\dist\installer $name)
    $hash = (Get-FileHash $setup.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $($setup.Name)"
}
$lines | Set-Content .\dist\installer\SHA256SUMS.txt -Encoding ascii
```

产物：

```text
dist\LanGit-Server\LanGit.Server.exe
dist\LanGit-Server\LanGit.Agent.exe
dist\LanGit-Studio\LanGit.Studio.exe
dist\installer\LanGit-Server-Setup-<版本>.exe
dist\installer\LanGit-Client-Setup-<版本>.exe
dist\installer\SHA256SUMS.txt
```

### 6. 安装验收

发布前必须在干净虚拟机完成：

- 客户端机（无 .NET/Git/OpenSSH）：只装客户端，启动 Studio，登录、克隆、提交、推送。
- 服务器机：只装服务器端，确认 `C:\Program Files\LanGit` 下 Server 与 Agent 同目录；首次配置向导完成；创建仓库；客户端可克隆/推送。
- 同机安装两个组件：先装一个包再装另一个，开始菜单出现两个入口，卸载信息只有一条；卸载后两个组件的文件都被删掉。
- 卸载只删程序文件，`%ProgramData%\LanGit` 的仓库、配置、审计数据保留。
- 从上一个 Release 安装后，Server 与 Studio 分别能通过“设置 → 程序更新”检查、下载并完成一次升级，且下载的是各自的包（不是整包）。
- 安装包版本与 Git tag 一致；`SHA256SUMS.txt` 与文件一致；签名文件 `signtool verify /pa /v` 通过。

### 7. GitHub 发布

安装程序不要提交进 Git 仓库；必须作为 GitHub Release 资产上传。

首次发布前：

- 若本地尚未初始化仓库：

```powershell
git init -b main
git remote add origin https://github.com/AdonisZeng/LanGit.git
```

- 若远程仓库已有提交，先 `git fetch origin` 并基于远程默认分支工作；禁止强推覆盖远程历史。
- 确保 `.gitignore` 至少包含：

```text
bin/
obj/
dist/
.vs/
```

提交并打 tag：

```powershell
git add .
git commit -m "chore(release): v0.1.0"
git tag v0.1.0
git push origin main
git push origin v0.1.0
```

GitHub → Releases → Draft a new release：

- Tag 选择 `v0.1.0`，标题 `LanGit v0.1.0`。
- 上传两个安装包与校验文件：`dist\installer\LanGit-Server-Setup-0.1.0.exe`、`dist\installer\LanGit-Client-Setup-0.1.0.exe`、`dist\installer\SHA256SUMS.txt`。
- 说明必须写清：服务器端装 `LanGit-Server-Setup-*`、客户端装 `LanGit-Client-Setup-*`；服务器端需 Git for Windows 2.35.2+ 与 OpenSSH Server；客户端零依赖（安装包内置 MinGit）；是否已签名；升级前备份数据库。
- 稳定版设为 latest；预发布勾选 pre-release。

或使用 GitHub CLI：

```powershell
gh release create v0.1.0 `
  .\dist\installer\LanGit-Server-Setup-0.1.0.exe `
  .\dist\installer\LanGit-Client-Setup-0.1.0.exe `
  .\dist\installer\SHA256SUMS.txt `
  --title "LanGit v0.1.0" `
  --notes "服务器端装 LanGit-Server-Setup，客户端装 LanGit-Client-Setup；服务器端需 Git for Windows 2.35.2+ 与 OpenSSH Server。"
```

规则：

- 单个 Release 资产必须小于 2 GiB；当前安装包远低于此限制。
- Release 资产不需要 Git LFS，也不占用仓库体积；禁止把 exe 提交进仓库。
- 私有仓库的 Release 资产匿名不可下载；对外分发使用公开仓库或内部文件服务器。
- GitHub 不会为 exe 签名；未签名安装包会触发 SmartScreen/杀软提示。
- 上传后必须从 Release 页面重新下载，校验 SHA256，并在干净机安装一次。

### 8. 升级与回滚

- 服务器升级：停止 Server → 用 `VACUUM INTO` 备份数据库，复制 `config\` 与 `repos\` → 运行新安装程序覆盖安装 → 启动 Server 执行迁移 → 校验 `authorized_keys`、hooks、`sshd`。
- 客户端升级：通过程序内更新或安装包覆盖安装；`%APPDATA%\LanGit\` 配置保留。
- 服务端 `/api/system/info` 的 `minClientVersion` 是客户端兼容门槛。
- 回滚：恢复升级前数据库与旧版安装包；不要依赖 EF Core 反向迁移。
- 卸载保留 `%ProgramData%\LanGit`；确认不再需要后人工删除。

### 9. 程序内更新契约（GitHub Releases）

客户端 Studio 与服务器 Server 的“设置 → 程序更新”直接读取 GitHub Releases，不经过 LanGit Server。

- API：`GET https://api.github.com/repos/AdonisZeng/LanGit/releases/latest`。
- 当前版本来自入口程序集版本；发布必须通过 `build.ps1 -Version <版本>` 注入，不要手工修改 `LanGitConstants.ServerVersion`。`MinClientVersion` 仅在需要阻断旧客户端时调整。
- Release 必须是正式版并设为 latest；pre-release 与 draft 会被更新检查忽略。
- Tag 必须是合法 SemVer（`v0.1.0` 或 `0.1.0`）。
- Release 资产必须同时包含：
  - `LanGit-Server-Setup-<版本>.exe`（Server 用它自更新）
  - `LanGit-Client-Setup-<版本>.exe`（Studio 用它自更新）
  - `SHA256SUMS.txt`，两行，每行格式为 `<sha256>  <安装包文件名>`
- 客户端按组件前缀挑选资产：`LanGit-Client-Setup-*` 只给 Studio，`LanGit-Server-Setup-*` 只给 Server；两个包不要互相改名或混用。
- 旧版整合包 `LanGit-Setup-<版本>.exe` 仅作为兜底兼容（老客户端只认这个前缀）。已发布的旧 Release 不要动；新 Release 不要只传整合包。
- **过渡说明**：已发布的 `v0.3.0` 及更早客户端只认 `LanGit-Setup-<版本>.exe`。第一个拆分包 Release（如 `v0.4.0`）发布后，这些老客户端会提示“缺少 LanGit-Setup-<版本>.exe”，需手动下载一次对应组件包装上；从该版本起才能用程序内更新只下自己那一半。不要把客户端包改名成 `LanGit-Setup-*` 来“兼容”——老 Server 会带 `/COMPONENTS=server` 下载它，装出来的却是客户端文件。
- 不要重命名或删除已发布 Release 的资产；旧客户端会按资产 URL 下载。
- 更新流程：检查 → 下载**本组件对应的那个包**到 `%TEMP%\LanGit\Updates\` → 校验 SHA256 → 启动安装包（`/COMPONENTS=server|client /CLOSEAPPLICATIONS /NORESTART`）→ 当前进程退出 → Inno 的 postinstall 重新启动程序。
- 新包是单组件包、没有 `[Components]`，`/COMPONENTS` 会被 Inno 忽略；保留该参数只是为了兼容旧版整合包（旧包有 server/client 两个组件，需要预选，否则会装成完整安装）。
- 仓库必须是公开的；私有仓库的 Release 资产匿名不可下载，更新功能会返回明确错误。
- 当前为手动检查更新，不做启动自动检查，避免 GitHub API 限流。
- 每次发布后必须做一次升级验收：安装上一个版本 → 检查更新 → 下载 → 安装 → 版本变化且数据保留。

### 10. 禁止事项

- 禁止用 `bin\Release` 当发布物；必须使用 `dist\` 下的 publish 产物。
- 禁止只发布 Server 而不带 Agent，或把 Agent 作为独立用户入口。
- 禁止提交 `bin/`、`obj/`、`dist/`、`.vs/`、任何 exe/pdb。
- 禁止在未完成第 6 节验收的情况下发布。
- 禁止在 Release 说明中省略服务器端前置依赖、签名状态或校验和。
