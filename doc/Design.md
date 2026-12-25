# LanGit 详细设计文档

> 版本：v0.3（设计基线）
> 日期：2026-12-07
> 状态：安全加固修订版

## 修订记录

| 版本 | 日期 | 变更 |
|---|---|---|
| v0.1 | 2026-12-07 | 初版：总体架构、SSH 身份链、权限、数据、API、里程碑 |
| v0.2 | 2026-12-07 | 拆分 `LanGit.Agent`；修正 ACL 与密钥存储；hooks 外置并改为 per-ref 校验；补 Maintainer、错误码、测试策略、SLO、运维与客户端缺口；移除对已删除 Plan.md 的引用 |
| v0.3 | 2026-12-07 | 保护分支新建收紧；公钥吊销改为软删除；hooks fail-closed；仓库名大小写与保留名；RSA-SHA2/libssh2 版本风险；quarantine 与权限重查；仓库状态机；hooks 改回 pre-receive 原子拒绝；审计 spool；登录锁定、最后管理员、首登改密；数据/API/运维/Studio/测试补强 |
| v0.4 | 2026-12-12 | 建仓权限收紧：ReadOnly 不参与建仓，成员级别授予前过 `ValidateMemberGrant`；仓库存储位置可配置与可迁移：新增 `reposRoot`/`legacyReposRoots` 配置、`AgentConfig.RepoRoots` 多根目录放行、存储迁移服务与 API、设置页迁移入口、启动期补搬与按名字自愈；一并修正仓库 DTO 缺磁盘路径、维护/统计/打开目录写死默认根目录的问题 |

## 0. 文档定位与术语

本文档是 LanGit 当前唯一的设计基线。早期方案中与本文档冲突的内容，以本文档为准；早期 `Plan.md` 已从仓库移除，不再作为引用来源。

**术语**

| 术语 | 含义 |
|---|---|
| Server | `LanGit.Server.exe`，WPF 管理界面 + Kestrel REST API，管理员运行 |
| Agent | `LanGit.Agent.exe`，控制台程序，承载 ssh-shell 与 hooks，以 `lanssh` 身份运行 |
| Studio | `LanGit.Studio.exe`，开发者客户端 |
| Core | `LanGit.Core`，服务端共享领域逻辑与轻量 SQLite 访问 |
| Shared | `LanGit.Shared`，DTO、枚举、常量 |
| 裸仓库 | 只有版本数据、没有工作目录的 Git 仓库 |
| ssh-shell | SSH 强制命令入口，负责公钥到用户的映射与仓库权限校验 |
| 保护分支 | 禁止普通成员直推或强推的分支，默认 `main` |
| Maintainer | 仓库成员级别，允许向保护分支推送快进合并，不允许强推或删除 |

**命名约定**

- 界面与文档使用中文“仓库、用户、公钥、审计”。
- 实体名用单数 PascalCase（`Repository`），数据库表名用复数（`Repositories`），API 路径用小写复数（`/api/repos`）。
- Git 命令与配置键使用代码格式，例如 `git receive-pack`、`core.hooksPath`。

## 1. 目标与范围

### 1.1 产品目标

在局域网内用一台 Windows 电脑作为 Git 远程仓库服务器：

- 团队成员使用 Studio 完成克隆、提交、拉取、推送等日常操作。
- 管理员使用 Server 完成仓库、用户、权限、公钥与审计管理。
- 身份、权限与审计在 SSH 层和 Git hooks 层真实生效，而不只是界面开关。
- 发布物为自包含单文件：**客户端零依赖**（安装包内置 MinGit，目标机不需要另装 .NET、Git、OpenSSH Client）；服务端需要 Git for Windows 与 OpenSSH Server，这两项由首次配置向导检查。

### 1.2 一期（MVP）范围

**服务端**

- 首次配置向导：环境检查、专用 SSH 账户、目录与 ACL、`sshd` 配置、防火墙、管理员账号。
- 仪表盘：API 与 SSH 状态、仓库/用户统计、最近推送、日志。
- 仓库管理：创建、删除（进回收目录）、列表、克隆地址、成员、保护分支。
- 用户管理：创建、停用、重置密码、角色、SSH 公钥增删。
- 审计：推送成功/被拒记录入库，支持按仓库、用户、结果、时间筛选。
- 托盘与开机自启；关闭窗口最小化到托盘，API 继续运行。

**SSH 通道**

- 专用非管理员账户 `lanssh` + 全量托管的 `authorized_keys`。
- 强制命令壳：公钥 → 用户、仓库权限校验、注入身份环境变量。
- 外置 hooks：`pre-receive` 做整单原子保护，`post-receive` 做成功审计与 spool 兜底。
- 权限模型：全局角色 + 仓库成员 + 保护分支。

**客户端**

- 登录、仓库列表、克隆、打开本地仓库。
- 工作区状态、暂存/取消暂存、提交。
- 拉取、推送、进度提示、常见错误翻译。
- 提交历史、提交详情与差异、分支切换/新建。
- 首次使用的 SSH 密钥生成与公钥上传，不依赖 `ssh-keygen`。

**内部程序**

- Agent：随 Server 一起分发，不作为用户入口，不要求单独双击。

### 1.3 二期范围

- 冲突图形化解决（一期只做冲突列表 + 外部工具提示）。
- 内嵌 Git 终端。
- 提交历史的分支泳道图美化。
- 多服务器配置、仓库重命名/归档、批量操作。
- `--headless` 服务模式（Windows 服务）。
- 私钥口令界面、HTTPS、备份计划、审计保留策略。

### 1.4 非目标

- 不实现 Git 协议，传输复用 Git for Windows 的 `receive-pack` / `upload-pack`。
- 不做公网暴露、多租户、OAuth、代码评审、Issue、CI。
- 一期不支持 Git LFS、浅克隆、子模块完整管理与仓库镜像。
- 一期不提供服务端合并/MR；合并由 Maintainer 在本地完成后推送。

## 2. 总体架构

### 2.1 进程与部署视图

```text
┌────────────────────────── 服务器主机 ──────────────────────────┐
│                                                                │
│  LanGit.Server.exe  (WPF + Kestrel, requireAdministrator)      │
│   ├── 管理界面（WPF-UI）                                       │
│   ├── REST API  http://0.0.0.0:5100                            │
│   ├── EF Core + SQLite（data/lanssh.db）                       │
│   └── 配置、密钥、ACL、hooks 生成（config/, runtime/)          │
│                                                                │
│  sshd（Windows 服务, :22）                                     │
│   └── ssh-shell.cmd <keyId>                                    │
│        └── LanGit.Agent.exe --ssh-shell（asInvoker, lanssh）    │
│             └── git receive-pack / upload-pack                 │
│                  └── pre-receive / post-receive                │
│                       └── LanGit.Agent.exe --hook ...          │
│                                                                │
│  hooks 外部目录：%ProgramData%\LanGit\hooks\<repoId>\           │
└────────────────────────────────────────────────────────────────┘
                              ▲
                              │ REST + SSH
                    ┌─────────┴──────────┐
                    │ LanGit.Studio.exe  │
                    └────────────────────┘
```

关键点：

- Server 与 Agent 必须是两个进程：Server 带 `requireAdministrator` 清单，Agent 用 `asInvoker`，否则以 `lanssh` 身份启动会被 UAC 拒绝。
- SSH 推送链路不依赖 WPF 进程：管理界面退出后，`sshd` + Agent + 本地数据库仍可完成推送。
- Studio 只通过 REST 与 SSH 访问服务端，不包含管理功能。

### 2.2 为什么拆分 Agent（ADR-001）

单个 exe 同时承担管理界面与 SSH 辅助模式存在四个硬问题：

1. **UAC 清单冲突**：`requireAdministrator` 的 exe 无法由非管理员进程直接启动，`sshd` 以 `lanssh` 调用时会返回 `ERROR_ELEVATION_REQUIRED`。
2. **标准流可靠性**：Agent 需要继承 Git 的二进制 stdin/stdout/stderr；控制台程序比 GUI 子系统程序更可靠，且可用 `Console.OpenStandardInput/Output/Error()` 直接读写原始字节。
3. **退出码语义**：hook 的退出码决定推送是否被拒绝，控制台程序的退出码回传更直接。
4. **启动开销**：每次 push 启动 Agent 三次（ssh-shell、`pre-receive`、`post-receive`）；`pre-receive` 一次处理全部 ref，Agent 进程数不随 ref 数量增长（每个保护 ref 仍有一次 `git merge-base` 子进程）。独立的小型控制台单文件比 WPF + ASP.NET Core 单文件启动更轻。

因此：

| 程序 | 子系统 | 清单 | 运行身份 | 职责 |
|---|---|---|---|---|
| Server | WPF (`WinExe`) | `requireAdministrator` | 管理员 | 管理界面、REST API、配置维护 |
| Agent | Console (`Exe`) | `asInvoker` | `lanssh` | ssh-shell、hooks |
| Studio | WPF (`WinExe`) | `asInvoker` | 普通用户 | 开发者客户端 |

分发时 Server 目录包含 `LanGit.Server.exe` 与 `LanGit.Agent.exe`；用户仍然只双击 Server。Studio 仍是单文件。

### 2.3 通信路径

| 路径 | 协议 | 用途 |
|---|---|---|
| Studio → Server | HTTP/JSON + JWT | 登录、仓库列表、公钥、成员、审计查询 |
| Studio → Server | SSH（`git-receive-pack` / `git-upload-pack`） | 克隆、拉取、推送 |
| Server 本机 | 直接调用服务层 | 管理界面，不经过 HTTP |
| sshd → Agent | 强制命令 + `SSH_ORIGINAL_COMMAND` | 身份映射与传输授权 |
| Git → Agent | hooks + `LAN_GIT_*` 环境变量 + SQLite | 分支保护与审计 |

### 2.4 工程结构

```text
LanGit.slnx
├── LanGit.Core/                   服务端共享领域逻辑（net10.0）
│   ├── Paths/                     路径与仓库名校验
│   ├── Security/                  公钥解析、指纹、权限判定
│   ├── Data/                      轻量 SQLite 访问（Agent 使用）
│   └── Constants/                 环境变量名、表名、默认值
├── LanGit.Server/                 WPF 管理端 + Kestrel（net10.0-windows）
│   ├── App.xaml / App.xaml.cs
│   ├── app.manifest               requireAdministrator
│   ├── Api/                       Controllers、认证、中间件
│   ├── Data/                      AppDbContext、实体、迁移
│   ├── Services/                  业务服务
│   └── Views/ ViewModels/
├── LanGit.Agent/                  控制台 ssh-shell 与 hooks（net10.0）
│   ├── Program.cs                 解析 --ssh-shell / --hook
│   ├── Shell/                     强制命令处理
│   ├── Hooks/                     pre-receive、post-receive
│   └── app.manifest               asInvoker
├── LanGit.Shared/                 DTO、枚举（net10.0）
└── LanGit.Studio/                 WPF 客户端（net10.0-windows）
```

说明：

- `LanGit.Core` 只放服务端共享逻辑，避免 Agent 引用 WPF/ASP.NET Core。
- Server 通过 EF Core 访问数据库；Agent 通过 Core 中的 `Microsoft.Data.Sqlite` 轻量访问，二者共用同一套表结构与迁移。
- 两套数据访问必须由集成测试校验一致性（见 §12.2）。

### 2.5 运行前提

| 角色 | 前提 |
|---|---|
| 服务器 | Windows 10/11 x64；OpenSSH Server；Git for Windows **2.35.2+**；首次配置需管理员 |
| 客户端 | Windows 10/11 x64；无需 .NET、无需 Git、无需 OpenSSH Client |
| 网络 | 服务器放行 API 端口（默认 5100/TCP）与 SSH 端口（默认 22/TCP） |

Git 下限为 2.35.2：`safe.directory` 在该版本才引入，低于此版本无法解决“dubious ownership”。

### 2.6 现状 → 目标改造步骤

当前代码仍是 VS 模板：Server 是 `Microsoft.NET.Sdk.Web` + WeatherForecast，Studio 是空壳。改造顺序：

1. 新建 `LanGit.Core`、`LanGit.Shared`、`LanGit.Agent` 三个项目，加入 `LanGit.slnx`。
2. 把 `LanGit.Server` 改为 `Microsoft.NET.Sdk` + `UseWPF` + `FrameworkReference Microsoft.AspNetCore.App`，删除 `Program.cs` 顶层语句、WeatherForecast 与其控制器。
3. 添加 `App.xaml`、`MainWindow.xaml`、`app.manifest`（`requireAdministrator`），实现 Kestrel 生命周期与托盘。
4. 添加依赖：LibGit2Sharp、EF Core Sqlite/Design、JWT Bearer、WPF-UI、CommunityToolkit.Mvvm、`Microsoft.Data.Sqlite`（Agent/Core）。
5. 为 Agent 添加 `app.manifest`（`asInvoker`）与三个发布属性。
6. 为 Studio 添加 WPF-UI、CommunityToolkit.Mvvm、DI/Hosting，建立连接页与主界面骨架。
7. 按 M0 清单做技术验证，再进入业务实现。

## 3. 关键决策

### 3.1 SSH 通道（ADR-002）

选择 SSH 而不是 Smart HTTP：

- 复用 Windows OpenSSH 与 Git for Windows，不实现 smart HTTP 协议端点。
- 推送/拉取行为与原生 Git 一致，hooks 语义完整。
- 代价是 Windows 下的 `authorized_keys`、ACL 与 `StrictModes` 细节较多，集中在首次配置与 M0 验证。

被否决：服务端自实现 Smart HTTP + Token 鉴权。否决原因是协议端点、gzip/streaming 与 hooks 身份传递都要自己处理，偏离“复用成熟通道”。

### 3.2 SSH 身份链

所有成员共用专用账户 `lanssh`，每把公钥在 `authorized_keys` 中绑定强制命令：

```text
command="C:\ProgramData\LanGit\runtime\ssh-shell.cmd 12",no-port-forwarding,no-agent-forwarding,no-pty ssh-rsa AAAA... lanssh-key-12
```

示例仅示意格式；客户端实际生成 RSA 3072 密钥，原因见 §9.2 与 §14 的 libssh2/WinCNG 约束。

`ssh-shell.cmd` 由服务端生成，避免安装路径含空格时 `command=` 的引号问题：

```bat
@echo off
"C:\Program Files\LanGit\LanGit.Agent.exe" --ssh-shell --key-id %1
exit /b %errorlevel%
```

链路：

1. Studio 走 `ssh://lanssh@host:22/Repo.git`。
2. `sshd` 公钥认证命中某条 `command=`，执行 `ssh-shell.cmd <keyId>`。
3. Agent 解析 `SSH_ORIGINAL_COMMAND`，只允许 `git-upload-pack` / `git-receive-pack`。
4. Agent 用 `keyId` 查库得到用户，校验用户状态与仓库权限。
5. 注入 `LAN_GIT_*` 环境变量与 hooks 路径覆盖，启动 `git receive-pack` / `git upload-pack`。
6. Git 执行 `pre-receive` 与 `post-receive`，由 Agent 完成整单分支保护与审计。

### 3.3 专用账户与最小权限

- 账户名默认 `lanssh`，非管理员，随机密码且不对外使用。
- 公钥只存在于 `C:\Users\lanssh\.ssh\authorized_keys`，不污染管理员账户。
- `authorized_keys` 对 `lanssh` **只读**，防止该账户追加任意 `command=` 绕过强制命令。
- 仓库、数据目录单独授权；配置与密钥目录对 `lanssh` 不可读。

### 3.4 服务端形态

- Server 是唯一的图形管理入口，承载 WPF、Kestrel、EF Core 与配置维护。
- 以管理员身份运行（`requireAdministrator`），因为要创建账户、改 `sshd_config`、写受保护目录与防火墙规则。
- 关闭窗口 = 最小化到托盘；退出会停止 API，但 SSH 推送仍可用。
- 开机自启通过任务计划（最高权限、登录时运行），避免每次启动弹 UAC。
- 任务计划是“登录时运行”：服务器重启后若无人登录，REST API 不可用；`sshd` 作为服务仍运行，SSH 推送不受影响。需要无人值守时启用二期的 `--headless` 服务模式。
- 被否决：内置 Web 管理台、独立 `LanGit.Admin.exe`、合并进 Studio。否决原因是多一套 UI 或职责重叠。

### 3.5 Git 引擎

| 位置 | 选择 | 原因 |
|---|---|---|
| 服务端传输 | Git for Windows 的 `receive-pack` / `upload-pack` | 不重复实现协议，hooks 行为与原生 Git 一致 |
| 服务端仓库操作 | LibGit2Sharp + `git init --bare -b main` | 统计、引用、提交读取方便；初始化用 Git 保证 HEAD 行为 |
| 客户端 | LibGit2Sharp | 客户端不需要安装 Git |
| Agent 权限检查 | `Microsoft.Data.Sqlite` 直接 SQL | 避免 EF Core 启动开销，降低每次 push 延迟 |

### 3.6 技术栈清单

| 层 | 选型 |
|---|---|
| 运行时 | .NET 10（Server/Studio `net10.0-windows`，Core/Agent/Shared `net10.0`） |
| 服务端 UI | WPF + WPF-UI + CommunityToolkit.Mvvm |
| 服务端 HTTP | ASP.NET Core（Kestrel）+ JWT Bearer |
| 数据 | EF Core + SQLite（WAL）；Agent 用 `Microsoft.Data.Sqlite` |
| Git | LibGit2Sharp（本地状态/提交/历史）+ 客户端内置 MinGit（网络 clone/fetch/pull/push）；服务端另需 Git for Windows 2.35.2+ |
| 客户端 UI | WPF + WPF-UI + CommunityToolkit.Mvvm |
| 客户端安全 | JWT + DPAPI（`ProtectedData`） |
| 日志 | `Microsoft.Extensions.Logging` + 文件 sink；Server/Agent 分文件 |
| 发布 | `PublishSingleFile` + `SelfContained` + `win-x64` |

## 4. SSH 通道设计

### 4.1 账户、目录与 ACL

`lanssh` 创建要点：

- `New-LocalUser` 创建，随机强密码，只加入 `Users` 组。
- 明确关闭密码登录；建议在本地安全策略中“拒绝本地登录”，但需 M0 验证不影响 SSH 公钥登录。
- **家目录解析不可依赖 `ProfileList`**：`New-LocalUser` 不写 `HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\<SID>`，只有交互式登录才会创建。sshd 的 `pwd.c` 读该键的 `ProfileImagePath` 作为家目录，读不到就回退到 `GetWindowsDirectoryW()`（`C:\Windows`）。因此账户缺注册项时，公钥写在 `C:\Users\lanssh\.ssh\authorized_keys` 也永远不被读取，客户端只会看到 `Permission denied (publickey)`，而服务端账户、目录、ACL 全部正常。
  - **不要试图手工补注册项**：ProfSvc 会校验目录所有者与注册项状态，判定失败就把键改名成 `<SID>.bak`（`State=32768`），之后每次登录都新建临时配置文件 `C:\Users\TEMP*`。实测表现为「补一次好一次，重启或下次登录又坏」，同时 `$HOME` 变成 `C:\Users\TEMP`。
  - 处置：公钥可见性完全由 sshd 托管块的 `AuthorizedKeysFile` **绝对路径**保证，绕开家目录解析；`SshHomeResolver.GetUserHomePath` 只负责给出这个绝对路径的落点（`%SystemDrive%\Users\<用户>`），不再读写注册表。
  - 所有落盘到家目录的路径（`authorized_keys`、`.gitconfig`、目录 ACL）必须走 `LanPaths.GetUserProfilePath`，禁止按 `%SystemDrive%\Users\<用户>` 硬拼。
  - 健康检查与客户端接入指引需单独校验“公钥文件位置是否与 sshd 一致”，账户存在不等于通道可用（见 `SshConfigService.CheckSshKeyReadiness`）。
- **Git 配置必须用环境注入，不能依赖 `$HOME`**：账户没有可用配置文件时 `$HOME` 指向 `C:\Users\TEMP*`，写在 `C:\Users\lanssh\.gitconfig` 的 `safe.directory` 永远读不到，推送会以 `detected dubious ownership` 失败。Agent 在 `InjectTrustedEnvironment` 里用 `GIT_CONFIG_COUNT` 注入 `core.hooksPath` 与 `safe.directory=*`，与 `$HOME` 无关。
- **Agent 的标准流必须显式桥接**：sshd 交给 Agent 的 stdin/stdout 是管道，`ProcessStartInfo` 不重定向时子进程继承句柄，实测会「git 已启动、进程还活着，但协议数据一个字节都不流动」，客户端表现为 clone/push 永久挂起且 stdout 为空。`SshShellHandler.StartGitAsync` 必须 `RedirectStandard*` 并用 `BridgeAsync` 按字节双向搬运（Git 是二进制协议，禁止文本编码转换）。
- **wrapper 必须指向与 Server 同目录的 Agent**：`runtime\ssh-shell.cmd` 里的路径由 `AgentLocator.FindExecutable` 决定。开发机上它会回退到 `LanGit.Agent\bin\Debug\...`，若该 wrapper 被写进生产环境，sshd 会一直调用那份旧 Agent，改了代码也不生效。排查时先确认 wrapper 内容。
- 确保 `C:\Users\lanssh` 与 `.ssh` 存在，并设置下列 ACL。
- 确保 `C:\Users\lanssh\AppData\Local\Temp` 存在且可写：Agent 是单文件发布，首次运行需要解压原生库。

| 路径 | 内容 | Administrators | SYSTEM | lanssh | 说明 |
|---|---|---|---|---|---|
| `%ProgramData%\LanGit\config\` | `config.json`、`secrets.dat` | 完全控制 | 完全控制 | 无 | 关闭继承；Agent 不可读 |
| `%ProgramData%\LanGit\data\` | `lanssh.db`、Agent 日志 | 完全控制 | 完全控制 | 修改 | Agent 需要写审计 |
| `%ProgramData%\LanGit\runtime\` | `ssh-shell.cmd`、`agent.json` | 完全控制 | 完全控制 | 读取与执行 | 不含秘密 |
| `%ProgramData%\LanGit\repos\` | 裸仓库（默认根目录，可迁移） | 完全控制 | 完全控制 | 修改 | Git 对象/引用写入 |
| `<reposRoot>\` | 迁移后的裸仓库根目录 | 完全控制 | 完全控制 | 修改 | 目标盘由管理员选择；迁移时用 `icacls /grant` 增量授权，保留原有继承 |
| 旧仓库根目录（遗留） | 尚未搬走的裸仓库 | 完全控制 | 完全控制 | 修改 | 仅在有仓库未搬完时继续对 `lanssh` 放行 |
| `%ProgramData%\LanGit\hooks\<repoId>\` | `pre-receive`、`post-receive` | 完全控制 | 完全控制 | 读取与执行 | 外置 hooks，防篡改 |
| `%ProgramData%\LanGit\logs\` | Server 日志 | 完全控制 | 完全控制 | 无 | 可能含敏感信息 |
| `%ProgramData%\LanGit\backup\` | 升级前数据库备份 | 完全控制 | 完全控制 | 无 | |
| `%ProgramData%\LanGit\trash\` | 删除仓库 | 完全控制 | 完全控制 | 无 | |
| `C:\Program Files\LanGit\` | Server 与 Agent | 完全控制 | 完全控制 | 读取与执行 | Agent 需被执行 |
| `C:\Users\lanssh\.ssh\` | `authorized_keys` | 完全控制 | 完全控制 | 读取与执行 | 只读，防绕过 |
| `C:\Users\lanssh\.gitconfig` | `safe.directory` | 完全控制 | 完全控制 | 读取 | 只读 |

要点：

- `config\`、`hooks\`、`.ssh\` 必须关闭 ACL 继承并显式设置权限。
- `lanssh` 对 `authorized_keys` 只读：若它能写，就能追加 `command="cmd.exe /c ..."` 的公钥行，强制命令形同虚设。
- `lanssh` 对 hooks 只读：hooks 外置后，即使仓库目录可写，也改不到 `pre-receive` / `post-receive`。
- 先确认 `sshd` 的服务账户（`sc qc sshd`）；若不是 SYSTEM，把 ACL 中的 SYSTEM 追加/替换为该服务账户，保证它能读取 `authorized_keys` 与 `.ssh`。
- 排查“公钥明明存在却 Permission denied”时，先用 `sshd -d -f <临时配置>` 起一个调试实例，日志里的 `Accepted key ... found at <路径>` 会直接给出 sshd 实际读取的路径；也可在 `sshd_config` 加 `LogLevel DEBUG3` 后看 `C:\ProgramData\ssh\logs\sshd.log`。

`C:\Users\lanssh\.gitconfig` 只保留：

```ini
[safe]
    directory = *
```

不再写 `init.defaultBranch`：建仓由管理员身份的 Server 执行，读不到 `lanssh` 的配置；建仓直接使用 `git init --bare -b main`。

### 4.2 sshd 配置

服务端在首次配置与“重新应用 SSH 配置”时幂等维护：

- 确认 `sshd` 服务存在并运行，启动类型为自动。
- `PubkeyAuthentication yes`。
- 至少对 `lanssh` 禁用密码认证。
- 追加 `Match User lanssh` 段：

```text
Match User lanssh
    PasswordAuthentication no
    AllowTcpForwarding no
    AllowAgentForwarding no
    PermitTTY no
    X11Forwarding no
```

- 不设置全局 `AllowUsers`，避免影响管理员自己的 SSH 使用。
- 不设置 `AcceptEnv LAN_GIT_*` / `AcceptEnv GIT_*`，防止客户端注入身份或配置；Agent 仍会做环境变量白名单。
- 配置使用 `# BEGIN LanGit` / `# END LanGit` 托管块，重写时整块替换，避免重复追加；块缺失时补写。
- `Port` 是全局指令，单独写入文件最前面的 `# LanGit global BEGIN` / `# LanGit global END` 块，不能放进 `Match User` 块内。
- 检测 `HKLM\SOFTWARE\OpenSSH\DefaultShell`：若是 PowerShell，提供 `.ps1` wrapper 并验证退出码/stderr；或者在向导中明确提示将 DefaultShell 改为 `cmd.exe`。两种方式都必须 M0 实测。
- 修改后重启 `sshd`；重启会断开现有 SSH 会话，界面需二次确认并提示。
- 防火墙放行 SSH 端口与 API 端口，默认限制 `LocalSubnet`；端口变化时按当前配置重建规则。
- 写入新 `Port` 前注释掉首个 `Match` 之前原有的全局 `Port` 指令（避免多值叠加导致新旧端口同时监听）；重启 sshd 前先执行 `sshd -t` 校验，失败自动恢复原配置且不重启。

### 4.3 authorized_keys 生成

服务端维护全量文件，规则：

- 只输出同时满足 `User.IsEnabled=1` 且 `SshKey.IsActive=1` 的公钥；吊销（`RevokedAt` 非空）或用户停用的行一律移除。
- 每把启用的公钥生成一行，`command` 指向 `ssh-shell.cmd` 并带 `keyId`。
- 关闭 `pty`、端口转发、Agent 转发；X11 由 `Match User` 关闭。
- 公钥规范化为 `type base64`，注释固定为 `lanssh-key-<id>`。
- 指纹使用 SHA256（Base64，无填充），入库唯一，防止同一把公钥绑定多个用户。
- 写入前校验 ACL；写入失败时在管理界面提示具体原因（文件占用、权限、StrictModes）。
- 文件对 `lanssh` 只读；`sshd` 以 SYSTEM 读取。
- 文件属主设为 `lanssh`，ACL 仅授予其读取；写入采用“临时文件 + 原子替换”，避免半写导致所有 SSH 登录失败。
- 属主与 `StrictModes` 的兼容性在 M0 实测；若当前 sshd 版本要求管理员属主，按实测调整属主，但始终不授予 `lanssh` 写权限。

### 4.4 ssh-shell 处理流程

```text
清理客户端可注入的环境
  └─ 丢弃继承的 LAN_GIT_* / GIT_CONFIG_* / GIT_CONFIG_PARAMETERS
解析 --key-id
  └─ 查 SshKey + User，key 未启用、用户不存在或停用 → 拒绝
读取 SSH_ORIGINAL_COMMAND
  └─ 为空 → 拒绝
解析命令
  └─ 只接受 git-upload-pack / git-receive-pack + 单个仓库路径
规范化仓库名（大小写不敏感）
  └─ 去引号、反斜杠转正斜杠、去前导斜杠、去尾部 .git
  └─ 校验 ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$
  └─ 拒绝 . / .. / 结尾点或空格 / 保留名（首个点号前的词干忽略大小写）
查仓库（Name COLLATE NOCASE，使用 DiskPath）
  └─ 不存在 → 拒绝
检查仓库状态
  ├─ upload-pack：Active 或 Maintaining
  └─ receive-pack：仅 Active；Maintaining/Deleting → 拒绝
获取仓库会话锁
  └─ 以 FileShare.Read 打开 data\locks\<repoId>.lock 并保持到进程结束
  └─ 维护/删除持有独占锁时获取失败 → 拒绝
权限判定
  ├─ upload-pack：Admin，或成员 Read/Write/Maintainer
  └─ receive-pack：Admin，或成员 Write/Maintainer
receive-pack 前置检查 hooks
  └─ pre-receive / post-receive 缺失 → fail-closed 拒绝
注入可信环境变量与 hooks 路径
启动 git receive-pack / upload-pack
  └─ 绝对路径、单独参数、继承 stdin/stdout/stderr
返回子进程退出码
```

标准流：

- 使用 `Console.OpenStandardInput()` / `OpenStandardOutput()` / `OpenStandardError()` 原始字节流，避免编码转换破坏 pack 数据。
- 认证成功后尽力更新 `SshKeys.LastUsedAt`；失败只记日志，不影响本次会话。
- 错误信息统一写 stderr，前缀 `LanGit: `，例如：

```text
LanGit: 你没有仓库 Demo 的写权限。
```

Git 客户端会显示为 `remote: LanGit: ...`，Studio 可原样展示。

### 4.5 环境变量约定

| 变量 | 含义 |
|---|---|
| `LAN_GIT_USER_ID` | 用户主键 |
| `LAN_GIT_USER_NAME` | 登录名 |
| `LAN_GIT_ROLE` | `Admin` / `Developer` / `ReadOnly` |
| `LAN_GIT_REPO_ID` | 仓库主键 |
| `LAN_GIT_REPO_NAME` | 仓库名 |
| `LAN_GIT_KEY_ID` | 本次使用的公钥主键 |
| `LAN_GIT_OPERATION` | `upload-pack` / `receive-pack` |
| `LAN_GIT_CLIENT` | 取自 `SSH_CLIENT` 的客户端地址 |

同时注入 hooks 路径覆盖：

```text
GIT_CONFIG_COUNT=1
GIT_CONFIG_KEY_0=core.hooksPath
GIT_CONFIG_VALUE_0=C:/ProgramData/LanGit/hooks/12
```

该覆盖等价于 `git -c core.hooksPath=...`，优先级高于仓库配置，避免用户或异常进程改仓库 `config` 绕过 hooks。

约定：

- `LAN_GIT_*` 只是身份线索，不作为授权依据；`pre-receive` 必须按 `UserId`、`KeyId`、`RepoId` 重新查库，确认用户启用、公钥启用、成员权限与仓库状态仍然有效。
- `pre-receive` 内再启动 `git merge-base` 等子进程时，保留 Git 传入的 `GIT_DIR`、`GIT_QUARANTINE_PATH`、`GIT_ALTERNATE_OBJECT_DIRECTORIES`、`GIT_OBJECT_DIRECTORY`；清除 `GIT_CONFIG_*` 与 `GIT_CONFIG_PARAMETERS`，防止配置注入。

### 4.6 hooks 安装与执行

hooks 不放仓库内，而是放在：

```text
%ProgramData%\LanGit\hooks\<repoId>\
```

ACL 为 Administrators/SYSTEM 完全控制、`lanssh` 读取与执行。这样即使仓库目录可写，也改不到 hook。

每个仓库两个 hook，内容为 LF 换行的 sh 脚本：

```sh
#!/bin/sh
exec "C:/Program Files/LanGit/LanGit.Agent.exe" --hook pre-receive
```

```sh
#!/bin/sh
exec "C:/Program Files/LanGit/LanGit.Agent.exe" --hook post-receive
```

**fail-closed 前置条件**

- `ssh-shell` 在处理 `receive-pack` 前检查该仓库的 `pre-receive` 与 `post-receive` 是否存在；缺失直接拒绝，不启动 `git receive-pack`。
- 建仓顺序：`git init --bare -b main` → 写入并校验 hooks → 插入数据库行；任一步失败则删除仓库目录，避免“仓库已可见但无保护”的中间态。
- Server 启动时与每 10 分钟巡检中修复缺失或被改动的 hooks；巡检只是兜底，传输层始终 fail-closed。

**pre-receive（整单原子）**

- 一次性读入全部 `old new ref` 行，再统一裁决；任一 ref 违规则整单拒绝，不做部分成功。
- 重新查库校验身份：`UserId`、`KeyId`、`IsEnabled`、当前成员级别、仓库 `State`；`LAN_GIT_ROLE` 等环境变量只作线索，不作授权依据。
- 仅 `refs/heads/*` 受保护分支规则约束；标签更新放行（一期不做标签保护）。
- 无任何 `refs/heads/*` 的空仓库：首次推送必须包含 `DefaultBranch`；Write 只能创建默认分支，Maintainer/Admin 可创建任意分支。
- 非空仓库的保护分支：
  - 新建（`old` 全零）：仅 Maintainer/Admin；Write 拒绝，避免抢注尚不存在的保护分支。
  - 删除（`new` 全零）：仅 Admin。
  - 快进：Admin 或 Maintainer。
  - 非快进/强推：仅 Admin。
- 快进判定：`git merge-base --is-ancestor <old> <new>`。子进程必须继承 `GIT_DIR`、`GIT_QUARANTINE_PATH`、`GIT_ALTERNATE_OBJECT_DIRECTORIES`、`GIT_OBJECT_DIRECTORY`，否则看不到 quarantine 中的待推对象；退出码 0 为快进，1 为非快进，其他为错误并按拒绝处理。
- 零 SHA 用 `^0+$` 判断，兼容 SHA-1 的 40 位与 SHA-256 的 64 位。
- 拒绝时：聚合所有违规 ref 与原因，写 `RejectedPush` 审计（共享一个 `PushId`；写库失败则写 spool），向 stderr 逐条输出，退出码 1。
- 整单原子语义由 ADR-008 记录；被否决的 per-ref 方案见附录 C。

**post-receive（成功审计 + spool）**

- 读取 stdin 的 ref 更新，为本次推送生成 `PushId`。
- 先写 `data\spool\<pushId>.jsonl`，再尝试写数据库；数据库失败时保留 spool，由 Server 后台补录。
- 任何异常只记录日志，退出码 0，不影响已完成的推送。
- Server 每分钟扫描 spool，按 `(PushId, RefName)` 去重入库，成功后删除文件；正常路径即时入库，故障路径补齐后一致。
- 空仓库首推已由 `pre-receive` 强制包含默认分支，HEAD 在 `git init -b main` 时已指向默认分支，无需额外改写。

**身份缺失与兜底**

- `LAN_GIT_USER_ID` 缺失时，Agent 检查当前进程是否持有提升后的管理员令牌：
  - 是：视为本机维护，记录为 `system` 并放行。
  - 否：直接拒绝。
- 仓库识别优先使用 `LAN_GIT_REPO_ID`；缺失时用 `GIT_DIR` 定位仓库，并校验其路径位于 `repos\` 之下。
- 数据库不可用时，`pre-receive` 拒绝推送（fail-closed），并把拒绝审计写入 spool；`post-receive` 只写 spool，不阻塞推送。

### 4.7 威胁模型与安全边界

| 威胁 | 防护 |
|---|---|
| 普通成员获得交互式 shell | `command=` 强制命令 + `PermitTTY no` + 只允许两种 Git 服务 |
| 成员修改 `authorized_keys` 提升权限 | 文件对 `lanssh` 只读 |
| 成员修改 hooks 绕过保护 | hooks 外置 + `lanssh` 只读 + `GIT_CONFIG_*` 强制覆盖 + 传输层 fail-closed |
| hooks 目录缺失导致静默放行 | `ssh-shell` 启动 `receive-pack` 前校验两个 hook 存在，缺失即拒绝 |
| 成员读取 JWT 密钥伪造 Admin | 密钥移出数据库，存入 `config\secrets.dat`，`lanssh` 不可读 |
| 成员通过 `lanssh` 读取密码哈希 | 密码哈希移出 `data\lanssh.db`，存入 `config\secrets.dat` |
| 路径穿越访问仓库外文件 | 仓库名白名单 + 大小写归一 + 绝对路径拼接 + `GIT_DIR` 与 `DiskPath` 必须落在 `agent.json` 的 `repoRoots` 集合内 |
| 存储迁移期间旧目录成为越权落盘点 | 旧根目录仅在仍有仓库未搬完时登记为放行根目录；全部搬完后从 `agent.json` 与 `config.json` 一并清除 |
| 客户端伪造 `LAN_GIT_*` / `GIT_*` | 不配置 `AcceptEnv`；Agent 丢弃继承值，只使用服务端计算结果 |
| 停用用户继续使用旧 Token | JWT 携带 `ver`，每次请求校验用户状态与 `TokenVersion` |
| 长连接期间权限被降级 | `pre-receive` 重新查库校验用户、公钥、成员级别与仓库状态 |
| 局域网明文 HTTP 嗅探密码/JWT | 已接受的残余风险：默认仅 `LocalSubnet`、短期 JWT；二期 HTTPS |
| 客户端私钥空口令被窃取 | 已接受的残余风险：私钥仅当前用户可读；二期支持口令或 DPAPI 包装 |
| 审计被篡改 | `lanssh` 只能通过 Agent 写审计；spool 提升可靠性但不防恶意篡改，完全防篡改需独立服务 |

## 5. 权限模型

### 5.1 全局角色

| 角色 | 能力 |
|---|---|
| `Admin` | 管理仓库、用户、成员、保护分支、审计；隐含所有仓库读写 |
| `Developer` | 访问被授权的仓库；按成员级别读、写或维护；可管理自己的公钥 |
| `ReadOnly` | 访问被授权的仓库，成员级别最多为 Read；可管理自己的公钥 |

仓库访问默认需要成员关系，Admin 例外。

### 5.2 仓库成员

| 成员级别 | 克隆/拉取 | 推普通分支 | 推保护分支（快进） | 强推/删除保护分支 |
|---|---|---|---|---|
| `Read` | 允许 | 拒绝 | 拒绝 | 拒绝 |
| `Write` | 允许 | 允许 | 拒绝 | 拒绝 |
| `Maintainer` | 允许 | 允许 | 允许 | 拒绝 |

约束：

- `ReadOnly` 用户只能被授予 `Read`。
- `Maintainer` 用于负责人/评审人，解决“保护分支只能 Admin 合并”的瓶颈。
- 非成员无法克隆、拉取、推送。
- Admin 无需成员关系即可访问所有仓库。
- 建仓发起者自动成为该仓库的 `Maintainer`：空仓库首推只能是默认分支，`Write` 级别推不上去，不授权就等于发布失败。
- 非管理员能否建仓由服务端 `config.json` 的 `AllowDeveloperCreateRepository` 控制，默认开启；关闭后只有 Admin 能建仓，非管理员收到 `repo.create_forbidden`。

### 5.3 保护分支与合并路径

- 一期按精确分支名配置，默认 `main`。
- Admin：可直推、强推、删除保护分支，全部写审计。
- Maintainer：可向已存在的保护分支推送快进合并；不能强推或删除；可创建尚不存在的保护分支。
- Write/Read：不能向已存在的保护分支推送；在非空仓库中也不能抢注尚不存在的保护分支。
- 空仓库首次推送必须包含 `DefaultBranch`：Write 只能创建默认分支，Maintainer/Admin 可创建任意分支。避免 Write 成员抢占 `main` 之外的保护分支。
- 合并路径：开发者在本地完成合并与冲突解决，由 Maintainer 推送到保护分支；一期不做服务端 merge/MR。
- 未受保护分支沿用 Git 默认行为；标签更新不受分支保护规则限制。
- 仓库处于 `Maintaining` 时只读；`Deleting` 时读写都拒绝。

### 5.4 权限矩阵

| 操作 | Admin | Maintainer | Write | Read | 非成员 |
|---|---|---|---|---|---|
| 登录、查看仓库列表 | 全部 | 成员仓库 | 成员仓库 | 成员仓库 | 无 |
| `upload-pack`（clone/pull） | 允许 | 允许 | 允许 | 允许 | 拒绝 |
| `receive-pack`（push） | 允许 | 允许 | 允许 | 拒绝 | 拒绝 |
| 推送保护分支（快进） | 允许 | 允许 | 拒绝 | 拒绝 | 拒绝 |
| 强推/删除保护分支 | 允许 | 拒绝 | 拒绝 | 拒绝 | 拒绝 |
| 推送自己发起的建仓（首推） | 允许 | 允许 | 允许 | 拒绝 | 拒绝 |
| 建仓（含客户端“发布本地仓库”） | 允许 | 允许（仅限自己发起的建仓） | 允许（仅限自己发起的建仓） | 拒绝 | 拒绝 |
| 删仓/成员/保护规则 | 允许 | 拒绝 | 拒绝 | 拒绝 | 拒绝 |
| 查看审计 | 允许 | 拒绝 | 拒绝 | 拒绝 | 拒绝 |
| 管理自己的公钥 | 允许 | 允许 | 允许 | 允许 | 无 |

### 5.5 判定点

| 层 | 判定内容 |
|---|---|
| REST API | JWT、角色、仓库成员、参数校验 |
| Agent（ssh-shell） | 公钥、用户状态、仓库存在性、读/写权限 |
| Agent（pre-receive） | 保护分支、快进/强推/删除、Maintainer、权限重查 |
| 管理界面 | 本地管理员身份（OS 级） |

## 6. 数据模型

### 6.1 实体关系

```text
User 1 ─── n SshKey
User 1 ─── n RepoMember n ─── 1 Repository
Repository 1 ─── n ProtectedBranch
Repository 1 ─── n AuditEntry
User 1 ─── n AuditEntry
```

### 6.2 表结构

**Users**

| 字段 | 类型 | 约束 | 说明 |
|---|---|---|---|
| Id | INTEGER | PK, 自增 | |
| UserName | TEXT | 唯一，非空 | 登录名 |
| DisplayName | TEXT | 非空 | 显示名 |
| Email | TEXT | 可空 | Git 提交默认邮箱 |
| Role | TEXT | 非空 | Admin/Developer/ReadOnly |
| IsEnabled | INTEGER | 非空 | 停用后不可登录、不可推送 |
| MustChangePassword | INTEGER | 非空，默认 0 | 管理员重置或新建用户后强制首登改密 |
| TokenVersion | INTEGER | 非空，默认 0 | 改密、改角色、停用时自增，使旧 JWT 失效 |
| CreatedAt | TEXT | 非空 | UTC ISO8601 |
| LastLoginAt | TEXT | 可空 | UTC |

密码哈希不在本表，见 §6.3。

**SshKeys**

| 字段 | 类型 | 约束 | 说明 |
|---|---|---|---|
| Id | INTEGER | PK | 同时写入 `authorized_keys` 的 keyId |
| UserId | INTEGER | FK, 非空 | |
| Title | TEXT | 非空 | 例如“办公室台式机” |
| PublicKey | TEXT | 非空 | 规范化后的 `type base64` |
| Fingerprint | TEXT | 唯一，非空 | SHA256 Base64；软删除后仍占用，防止重放 |
| IsActive | INTEGER | 非空 | 关闭后从 authorized_keys 移除 |
| RevokedAt | TEXT | 可空 | 吊销时间；非空即视为已吊销 |
| RevokedBy | TEXT | 可空 | Self/Admin；Admin 吊销禁止用户自行复活 |
| LastUsedAt | TEXT | 可空 | 最近一次成功使用时间，尽力更新 |
| CreatedAt | TEXT | 非空 | |

**Repositories**

| 字段 | 类型 | 约束 | 说明 |
|---|---|---|---|
| Id | INTEGER | PK | |
| Name | TEXT | 唯一，非空，`COLLATE NOCASE` | 仓库名，白名单校验；大小写不敏感 |
| Description | TEXT | 可空 | |
| DefaultBranch | TEXT | 非空 | 默认 `main` |
| State | TEXT | 非空 | Active/Maintaining/Deleting |
| DiskPath | TEXT | 非空 | 裸仓库绝对路径 |
| SizeBytes | INTEGER | 可空 | 缓存值 |
| LastCommitAt | TEXT | 可空 | 缓存值 |
| CreatedAt | TEXT | 非空 | |
| CreatedByUserId | INTEGER | FK | |

**RepoMembers**

| 字段 | 类型 | 约束 | 说明 |
|---|---|---|---|
| Id | INTEGER | PK | |
| RepositoryId | INTEGER | FK, 非空 | |
| UserId | INTEGER | FK, 非空 | |
| Access | TEXT | 非空 | Read/Write/Maintainer |
| CreatedAt | TEXT | 非空 | |
| 唯一约束 | | (RepositoryId, UserId) | |

**ProtectedBranches**

| 字段 | 类型 | 约束 | 说明 |
|---|---|---|---|
| Id | INTEGER | PK | |
| RepositoryId | INTEGER | FK, 非空 | |
| Pattern | TEXT | 非空 | 一期为精确分支名 |
| BlockDirectPush | INTEGER | 非空 | 默认 1 |
| BlockForcePush | INTEGER | 非空 | 默认 1 |
| 唯一约束 | | (RepositoryId, Pattern) | |

**AuditEntries**

| 字段 | 类型 | 约束 | 说明 |
|---|---|---|---|
| Id | INTEGER | PK, 自增 | |
| OccurredAt | TEXT | 非空，索引 | UTC，固定 7 位小数 |
| PushId | TEXT | 可空，索引 | 一次推送共享的 GUID；管理操作可空 |
| Operation | TEXT | 可空 | `receive-pack` / `upload-pack` / 管理操作名 |
| Action | TEXT | 非空 | Push/RejectedPush/RepoCreate/RepoDelete/MemberChange/ProtectionChange/KeyRevoke/UserCreate/UserUpdate/PasswordReset |
| Result | TEXT | 非空 | Success/Rejected |
| KeyId | INTEGER | 可空 | 本次推送使用的公钥 |
| UserId | INTEGER | FK, 可空 | 本机维护时为空 |
| UserName | TEXT | 可空 | 快照，防止用户改名后失真 |
| RepositoryId | INTEGER | FK, 可空 | |
| RepositoryName | TEXT | 可空 | 快照 |
| RefName | TEXT | 可空 | `refs/heads/main` |
| OldSha | TEXT | 可空 | |
| NewSha | TEXT | 可空 | |
| Reason | TEXT | 可空 | 拒绝原因 |
| ClientIp | TEXT | 可空 | 取自 `SSH_CLIENT` |

**Settings**

| 字段 | 类型 | 约束 | 说明 |
|---|---|---|---|
| Key | TEXT | PK | 只存非敏感配置 |
| Value | TEXT | 非空 | |

索引：

- `Users.UserName` 唯一，`COLLATE NOCASE`（登录名大小写不敏感）。
- `SshKeys.Fingerprint` 唯一（软删除行仍占位）。
- `Repositories.Name` 唯一，`COLLATE NOCASE`（避免 `Demo` / `demo` 指向同一 NTFS 目录）。
- `RepoMembers(RepositoryId, UserId)` 唯一。
- `ProtectedBranches(RepositoryId, Pattern)` 唯一。
- `AuditEntries(RepositoryId, OccurredAt)`、`AuditEntries(UserId, OccurredAt)`、`AuditEntries(Result, OccurredAt)` 普通索引。
- `AuditEntries(PushId, RefName)` 唯一部分索引（`PushId IS NOT NULL`），用于 spool 补录去重。

### 6.3 凭据与密钥存储

`config\secrets.dat` 使用 DPAPI `LocalMachine` 加密，ACL 仅 Administrators/SYSTEM；内容：

```json
{
  "jwtKey": "base64-32-bytes",
  "passwordHashes": {
    "zhangsan": "AQAAAA..."
  }
}
```

规则：

- `passwordHashes` 以**规范化登录名**（`Trim().ToLowerInvariant()`）为 key，而不是自增 `UserId`；登录名一期不允许修改，避免重命名迁移。
- JWT 签名密钥不进入 SQLite，避免 `lanssh` 读库后伪造 Admin Token。
- 密码哈希也不进入主库；Agent 不需要哈希，只读用户身份与角色。
- 登录时由 Server 读取 `secrets.dat` 校验；重置密码同时更新哈希、把 `TokenVersion` 加一、`MustChangePassword=1`。
- 创建用户：先生成哈希写 `secrets.dat`，再插入主库；主库失败则删除刚写入的哈希。重置密码：先写新哈希，再更新主库；主库失败则恢复旧哈希。
- `secrets.dat` 的读写由进程内 `SemaphoreSlim` 串行化，写入采用“临时文件 + 原子替换”，避免并发写或半写损坏。
- 文件损坏或无法解密时，Server 启动进入“凭据不可用”状态：本机管理界面仍可打开，提供“重置管理员密码”和“重新生成 JWT 密钥”，但 Studio 登录返回明确错误。
- 丢失 `secrets.dat` 的后果：所有 Token 失效、所有 Studio 密码需重置；Server 提供恢复入口。
- DPAPI `LocalMachine` 绑定当前机器：换机恢复备份后需要重新生成 JWT 密钥并重置密码，备份文档必须写明。
- `config\config.json` 与 `runtime\agent.json` 分离：前者含端口、路径等配置；后者只含 Agent 需要的 `dbPath`、`gitPath`、`repoRoot`、`hooksRoot`，不含秘密。

### 6.4 SQLite 约定

- 启动时执行 `PRAGMA journal_mode=WAL;`。
- 连接串带 `Default Timeout=5`，应对 hooks 与管理界面并发写。
- Server 启动时执行 EF Core 迁移；Agent 只读写数据，不执行迁移。
- Agent 使用 `Microsoft.Data.Sqlite` 直接 SQL；表名/列名由 Core 常量集中定义，集成测试校验与 EF 模型一致。
- 时间统一存 UTC，固定格式 `yyyy-MM-ddTHH:mm:ss.fffffffZ`（7 位小数），保证 TEXT 排序与时间排序一致；界面按本地时区显示。
- 统计缓存（`SizeBytes`、`LastCommitAt`）由后台任务每 10 分钟刷新，也支持手动刷新；目录枚举在后台线程执行。
- Server 启动时把残留的 `Maintaining` 状态复位为 `Active`（上次维护被中断），并在日志中告警；`Deleting` 保持不变，继续等待清理。
- 审计 spool 位于 `data\spool\`，由 Agent 写、Server 读；Server 启动时和每分钟各扫描一次。
- 仓库会话锁 `data\locks\<repoId>.lock`：Agent 以 `FileShare.Read` 持有整个会话；维护/删除以独占方式打开并等待在途会话结束，进程退出时句柄自动释放，不会留下陈旧计数。

## 7. REST API

### 7.1 约定

- 所有接口以 `/api` 为前缀，JSON 使用 camelCase。
- 认证：`Authorization: Bearer <jwt>`，HS256，有效期 12 小时；客户端在启动与工作区定时通过 `/api/auth/refresh` 续期。
- 错误统一返回 `ProblemDetails`，并附 `code` 字段。
- 分页统一请求 `page`（从 1 开始）与 `pageSize`（默认 20，最大 100），响应：

```json
{
  "items": [],
  "page": 1,
  "pageSize": 20,
  "total": 123
}
```

- 克隆地址由 Studio 组合：`ssh://lanssh@<连接地址>:<sshPort>/<repoName>.git`。

### 7.2 认证与账号

| 方法 | 路径 | 权限 | 说明 | 主要错误码 |
|---|---|---|---|---|
| POST | `/api/auth/login` | 匿名 | 用户名密码登录，返回 JWT 与用户信息 | `auth.invalid_credentials`、`auth.locked_out` |
| GET | `/api/auth/me` | 登录 | 当前用户信息与角色 | `auth.token_expired`、`user.disabled` |
| POST | `/api/auth/refresh` | 登录 | 用当前有效 Token 续期 12 小时，返回新 Token 与系统信息 | `auth.token_expired`、`user.disabled` |
| POST | `/api/auth/password` | 登录 | 修改自己的密码 | `auth.invalid_credentials`、`validation.failed` |
| GET | `/api/me/keys` | 登录 | 自己的公钥列表 | `auth.token_expired` |
| POST | `/api/me/keys` | 登录 | 上传公钥，返回指纹；每用户最多 10 把启用公钥 | `key.invalid`、`key.duplicate`、`key.revoked`、`key.limit_reached` |
| DELETE | `/api/me/keys/{keyId}` | 登录 | 软删除自己的公钥，允许日后重传 | `key.not_found` |

登录安全：

- 限流采用内存滑动窗口：单 IP 20 次失败 / 5 分钟，超限返回 429；单账号失败采用指数退避（1s→2s→4s→8s，上限 10s），不硬锁定账号，避免恶意锁死他人。重启后计数清零（二期可持久化）。
- 错误统一返回 `auth.invalid_credentials`，不区分“用户不存在/密码错误/已停用”，避免账号枚举；仅单 IP 达到阈值后返回 429 `auth.locked_out`。
- JWT 包含 `sub`、`role`、`ver`；认证中间件每次请求校验用户存在、启用、`TokenVersion` 匹配。
- `MustChangePassword=1` 时，除 `/api/auth/me` 与 `/api/auth/password` 外，其余接口返回 403 `user.must_change_password`。
- 停用用户、改角色、重置密码都会让旧 Token 立即失效。
- 公钥上传规则：
  - 已启用且指纹相同 → `key.duplicate`。
  - 曾被 Admin 吊销 → `key.revoked`，禁止复活。
  - 曾被用户自删 → 复用该行并重新启用。
  - 启用公钥达到 10 把 → `key.limit_reached`。
- Admin 吊销的行对普通用户不可见，用户不能删除或复活；只有 Admin 可以查看，并在二期提供彻底清除。

### 7.3 仓库

| 方法 | 路径 | 权限 | 说明 | 主要错误码 |
|---|---|---|---|---|
| GET | `/api/repos` | 登录 | 当前用户可见的仓库列表（不包含正在删除的 Deleting 仓库） | `auth.token_expired` |
| GET | `/api/repos/{id}` | 成员/Admin | 仓库详情与克隆信息 | `repo.not_found`、`perm.denied` |
| POST | `/api/repos` | Admin；Developer 视 `allowDeveloperCreateRepository` 而定 | 创建裸仓库并安装 hooks；先装 hooks 再写库。ReadOnly 一律拒绝 | `repo.name_taken`、`repo.invalid_name`、`repo.create_forbidden` |
| DELETE | `/api/repos/{id}` | Admin | 置 `Deleting` → 拒绝新会话 → 等待独占锁（在途会话结束，最多 60s）→ 移入回收目录 → 删除数据库行；超时保持 `Deleting`，支持再次调用或后台任务重试 | `repo.not_found`、`repo.deleting` |
| POST | `/api/repos/{id}/maintenance` | Admin | 置 `Maintaining` → 等待独占锁（最多 30s）→ `git gc` → 恢复 `Active`；超时则回滚状态并报错 | `repo.not_found`、`repo.locked` |
| GET | `/api/repos/{id}/members` | Admin | 成员列表 | `repo.not_found` |
| PUT | `/api/repos/{id}/members/{userId}` | Admin | 设置成员级别（Read/Write/Maintainer） | `repo.not_found`、`user.not_found`、`validation.failed` |
| DELETE | `/api/repos/{id}/members/{userId}` | Admin | 移除成员 | `repo.not_found` |
| GET | `/api/repos/{id}/protection` | Admin | 保护分支列表 | `repo.not_found` |
| PUT | `/api/repos/{id}/protection` | Admin | 覆盖保护分支列表 | `repo.not_found`、`validation.failed` |

存储位置相关接口（全部 Admin）：

| 方法 | 路径 | 说明 | 主要错误码 |
|---|---|---|---|
| GET | `/api/system/repository-storage` | 当前根目录、默认根目录、仍被放行的旧目录、待迁移仓库清单 | `auth.forbidden` |
| GET | `/api/system/repository-storage/check?root=` | 探测目标目录可写性、可用空间与待迁移数量，不修改配置 | `auth.forbidden` |
| PUT | `/api/system/repository-storage` | 切换根目录；`moveExisting=true` 时逐个仓库加独占锁后搬目录 | `repo.storage_invalid`、`repo.storage_unavailable` |
| POST | `/api/system/repository-storage/retry` | 把上次没搬完的仓库继续搬到当前根目录 | `repo.storage_invalid` |

### 7.4 用户与审计

| 方法 | 路径 | 权限 | 说明 | 主要错误码 |
|---|---|---|---|---|
| GET | `/api/users` | Admin | 用户列表 | `auth.forbidden` |
| POST | `/api/users` | Admin | 创建用户 | `user.name_taken`、`validation.failed` |
| PUT | `/api/users/{id}` | Admin | 修改显示名、邮箱、角色、启停；禁止停用/降级最后一个启用的 Admin | `user.not_found`、`user.last_admin`、`validation.failed` |
| POST | `/api/users/{id}/reset-password` | Admin | 重置为临时密码，置 `MustChangePassword=1` | `user.not_found` |
| GET | `/api/users/{id}/keys` | Admin | 查看某用户公钥 | `user.not_found` |
| DELETE | `/api/users/{id}/keys/{keyId}` | Admin | 软吊销公钥（`RevokedBy=Admin`），指纹永久占位 | `user.not_found`、`key.not_found` |
| GET | `/api/audit` | Admin | 审计查询：`repoId`、`userId`、`result`、`from`、`to`、分页 | `auth.forbidden` |
| GET | `/api/system/info` | 登录 | 版本、API 版本、最低客户端版本、SSH 端口与账户 | `auth.token_expired` |
| GET | `/api/system/health` | Admin | 数据库可写、Agent 存在、hooks 完整、sshd 状态、磁盘余量 | `auth.forbidden` |

### 7.5 登录响应示例

```json
{
  "token": "eyJhbGciOiJIUzI1NiIs...",
  "user": {
    "id": 2,
    "userName": "zhangsan",
    "displayName": "张三",
    "email": "zhangsan@example.com",
    "role": "Developer",
    "mustChangePassword": false
  },
  "system": {
    "serverVersion": "0.3.0",
    "apiVersion": 1,
    "minClientVersion": "0.3.0",
    "sshPort": 22,
    "sshUser": "lanssh"
  }
}
```

版本策略：

- 客户端版本低于 `minClientVersion`：阻断登录并提示升级。
- 客户端版本高于服务端：允许登录，但提示“客户端较新，部分功能可能不可用”；服务端忽略未知字段。
- `apiVersion` 为主版本整数，破坏性变更才递增。

### 7.6 错误码表

| code | HTTP | 含义 | 客户端动作 |
|---|---|---|---|
| `auth.invalid_credentials` | 401 | 用户名或密码错误 | 提示重试 |
| `auth.locked_out` | 429 | 失败次数过多 | 提示稍后再试 |
| `auth.token_expired` | 401 | Token 过期或失效 | 跳转登录页 |
| `auth.forbidden` | 403 | 角色不足 | 隐藏入口或提示无权限 |
| `user.disabled` | 403 | 用户被停用 | 提示联系管理员 |
| `user.must_change_password` | 403 | 必须先修改临时密码 | 跳转改密页 |
| `user.not_found` | 404 | 用户不存在 | 刷新列表 |
| `user.name_taken` | 409 | 登录名已存在 | 提示换名 |
| `user.last_admin` | 409 | 不能停用/降级最后一个启用 Admin | 提示先指定新管理员 |
| `repo.not_found` | 404 | 仓库不存在 | 刷新仓库列表 |
| `repo.name_taken` | 409 | 仓库名已存在（大小写不敏感） | 提示换名 |
| `repo.invalid_name` | 400 | 仓库名不合法 | 展示命名规则 |
| `repo.create_forbidden` | 403 | 服务器只允许管理员建仓 | 提示联系管理员 |
| `repo.locked` | 409 | 仓库维护中，暂不接受推送 | 提示稍后重试 |
| `repo.deleting` | 409 | 仓库正在删除 | 提示稍后刷新 |
| `perm.denied` | 403 | 无仓库访问权限 | 提示联系管理员 |
| `perm.read_only` | 403 | 只读成员尝试写操作 | 禁用写操作入口 |
| `key.invalid` | 400 | 公钥格式错误 | 展示格式要求 |
| `key.duplicate` | 409 | 公钥已启用 | 提示已存在 |
| `key.revoked` | 409 | 公钥曾被管理员吊销 | 提示联系管理员 |
| `key.limit_reached` | 409 | 启用公钥达到上限（10） | 提示先删除旧公钥 |
| `key.not_found` | 404 | 公钥不存在 | 刷新列表 |
| `validation.failed` | 400 | 参数校验失败 | 按字段提示 |
| `internal.error` | 500 | 未预期错误 | 展示追踪号 |

说明：端口占用、Git 缺失、Agent 缺失发生在 API 启动之前，无法通过 HTTP 返回。这类错误由启动弹窗与首次配置向导展示；运行期健康检查使用 `GET /api/system/health`。

分支保护拒绝发生在 SSH/hook 层，不出现在 REST 错误码中；Studio 通过 Git 的 `remote:` 文本识别并翻译。

## 8. 服务端应用设计

### 8.1 启动流程

1. 单实例互斥锁，避免重复启动占用端口。
2. 读取 `config\config.json`；不存在则进入首次配置向导。
3. 初始化日志；数据库迁移前先用 `VACUUM INTO` 备份到 `backup\pre-upgrade-<version>.db`。
4. 执行 EF Core 迁移；失败则不启动 API，弹窗给出恢复指引。
5. 复位残留的 `Maintaining` 状态；补录 `data\spool\` 中未入库的审计。
6. 校验 Agent、`authorized_keys`、hooks、`sshd` 状态；缺失时提示修复。
7. 启动 Kestrel（异步）；端口占用或权限失败时弹窗提示。
8. 显示主窗口；关闭窗口隐藏到托盘。

### 8.2 首次配置向导

| 步骤 | 内容 | 失败处理 |
|---|---|---|
| 1. 环境检查 | 管理员权限、Windows 版本、Agent、OpenSSH Server、Git 2.35.2+、`sshd` DefaultShell、端口占用 | 提供安装命令或下载链接，允许重试 |
| 2. 账户与目录 | 创建/复用 `lanssh`、创建 config/data/runtime/repos/hooks/spool 目录、设置 ACL | 显示具体失败路径 |
| 3. SSH 配置 | 写入 `ssh-shell.cmd`、按托管块配置 `sshd`、防火墙规则、`authorized_keys` | 展示配置差异与重启影响，允许跳过并稍后修复 |
| 4. 管理员账号 | 用户名、显示名、邮箱、密码 | 密码强度校验；写入 `secrets.dat` |
| 5. 客户端接入 | 按当前端口与网卡生成客户端登录页要填的地址、用户名与克隆地址示例 | 未检测到局域网网卡时提示用计算机名；绑定地址只监听本机时给出警告 |
| 6. 完成 | 展示状态摘要、克隆地址示例、Studio 使用说明 | 可复制信息 |

向导必须可重复执行：已存在的账户、目录、配置项不重复创建；检测到差异时以服务端模板为准修复。

### 8.3 页面与功能

| 页面 | 功能 |
|---|---|
| 仪表盘 | API/SSH 状态、仓库数、用户数、今日推送、最近审计、日志尾部 |
| 仓库 | 列表、创建、删除、成员、保护分支、克隆地址、打开目录、立即维护 |
| 用户 | 列表、创建、停用、重置密码、角色、公钥查看与吊销 |
| 审计 | 过滤、分页、推送详情、拒绝原因 |
| 客户端接入 | 客户端登录页三项填写值、本机可用局域网地址、部署检查清单、克隆地址示例、可复制的接入说明 |
| 设置 | 路径、端口、开机自启、仓库存储位置（查看/检查/迁移/继续迁移）、重新应用 SSH 配置、打开数据目录、备份、重置管理员密码、客户端接入地址 |

界面使用 WPF-UI 的 `NavigationView`、`DataGrid`、`ContentDialog`；管理操作直接调用服务层，不经过 HTTP。

仪表盘“今日推送”按 `AuditEntries.PushId` 去重统计，避免一次多 ref 推送被重复计数；管理操作审计不计入推送数。

### 8.4 托盘、自启与日志

- 使用 `System.Windows.Forms.NotifyIcon`，托盘菜单：打开主界面、启动/停止 API、退出。
- 关闭窗口拦截为隐藏；真正退出走托盘菜单。
- 开机自启通过任务计划创建，登录时以最高权限运行；设置页提供开关。
- 日志分流：
  - Server 与 Studio：`<exe 目录>\logs\<server|studio>-YYYYMMDD-HHmmss.txt`，由 `LanGit.Shared` 的 `AppLog` 统一写入。
  - Agent：`%ProgramData%\LanGit\data\logs\agent-YYYYMMDD.log`，`lanssh` 可写。
- 进程日志按“每次启动一个文件”组织：启动时以年月日时分秒新建 `.txt`，写入版本、程序目录、计算机、用户、操作系统与运行时横幅，之后单文件追加。同一秒内重复启动自动追加序号。
- 启动时清理 `logs` 中最后写入时间超过 7 天（`LanGitConstants.LogRetentionDays`）的 `.txt`，只处理本组件写入的文件并跳过当前会话文件，保证目录不膨胀。Server 另在后台任务中每天清理一次。
- exe 目录（如 `C:\Program Files\LanGit`）不可写时，自动退回到 `%LOCALAPPDATA%\LanGit\logs`，并在启动横幅中写一条 WARN，绝不因为日志失败阻断启动。
- Agent 日志按天滚动，单文件上限 10MB，超出后停止写入并写一条截断标记，防止 `lanssh` 被利用刷盘。
- 脱敏：日志不得出现密码、JWT、私钥内容、完整公钥；只记录指纹、用户名、仓库名、错误码。HTTP 请求日志不记录 `Authorization` 头。
- `authorized_keys` 重建加进程内锁，避免“公钥变更”与“用户停用”并发时互相覆盖；重建用原子替换。
- 监控项：磁盘剩余（低于 1GB 告警）、数据库与 WAL 大小、Agent 日志大小、hooks 完整性、`sshd` 状态。仪表盘与 `GET /api/system/health` 共用这些检查。

### 8.5 服务层划分

| 服务 | 职责 |
|---|---|
| `AuthService` | 登录、JWT 签发、密码校验、TokenVersion、锁定策略、首登改密 |
| `UserService` | 用户 CRUD、启停、重置密码、最后管理员保护 |
| `SshKeyService` | 公钥解析、指纹、软删除/吊销、重传规则、authorized_keys 重建 |
| `RepositoryService` | 建仓（先 hooks 后入库）、删仓状态机、统计、克隆信息、维护锁 |
| `PermissionService` | 角色与成员判定，供 API 复用；纯函数部分放 Core |
| `AuditService` | 审计写入、spool 补录、管理操作审计（建仓/删仓/成员/保护/吊销/停用） |
| `SshConfigService` | 账户、目录、ACL、sshd、防火墙、wrapper 维护 |
| `HookService` | 外置 hooks 安装、校验、修复 |
| `SettingsService` | 配置读写、JWT 密钥生成与轮换、凭据存储 |

### 8.6 后台任务

| 任务 | 频率 | 说明 |
|---|---|---|
| 审计 spool 补录 | 启动时 + 1 分钟 | 扫描 `data\spool\*.jsonl`，按 `(PushId, RefName)` 去重入库，成功后删除文件 |
| 统计刷新 | 10 分钟 | 计算仓库大小、最后提交时间，写缓存 |
| hooks 校验 | 启动时 + 10 分钟 | 重建缺失或被改动的 hook；传输层仍 fail-closed |
| 仓库维护 | 每周低峰 | 置 `Maintaining` → 拒绝新推送 → 独占仓库锁等待在途会话结束（超时 30s）→ `git gc --prune=now` → 恢复 `Active`；手动维护同样强制加锁 |
| 健康检查 | 1 分钟 | API、sshd、数据库可写性、磁盘余量、hooks 完整性 |
| 日志清理 | 每次启动 + 每天 | 删除 7 天前的进程日志 |
| 回收站清理 | 每天 | 删除 `trash\` 中超过 30 天的仓库 |
| 存储位置自愈 | 启动时 | 先按名字修复“目录已搬、数据库未改”的 `DiskPath`，再把没搬完的仓库补搬到当前根目录；失败只记日志 |
| 待删除仓库重试 | 独立循环：启动后立即 + 每 1 分钟 | 对残留 `Deleting` 仓库重试删除；短锁等待探测（500ms），仍被占用则下一轮继续，不阻塞 spool 补录与 hooks 巡检 |

统计刷新使用后台线程，避免 UI 卡顿；`SizeBytes` 是估算值，界面标注“约”。维护任务异常退出时，下次启动把残留 `Maintaining` 复位为 `Active`。

### 8.7 网络与账户安全

- API 默认绑定 `0.0.0.0:5100`，设置页允许改为指定网卡地址。
- 防火墙规则默认 `-RemoteAddress LocalSubnet`，限制局域网来源；SSH 规则同样默认局域网，管理员可按需放宽。
- 不给 `lanssh` 管理员权限，只加入 `Users`。
- 关闭 `lanssh` 的密码认证；建议“拒绝本地登录”，M0 验证不影响 SSH 公钥登录。
- Server 的管理界面无需应用层登录：运行它需要 Windows 管理员权限，信任边界是操作系统。

## 9. 客户端设计

### 9.1 页面结构

界面基线为 SourceTree 风格的三栏工作区。Studio 与 Server 共用同一套主题（`LanGit.Ui` 项目），
支持深色/浅色两种模式，两个界面右上角都有切换按钮，选择写入各自配置并在下次启动沿用。

- `LanGit.Ui/Themes/Palette.xaml`：只放颜色（深色默认值，33 支画笔 + 2 支渐变）。
- `LanGit.Ui/Themes/Controls.xaml`：控件样式与矢量图标，颜色一律用 `DynamicResource` 引用调色板。
- `LanGit.Ui/Theming/ThemeManager.cs`：切换主题时整体替换调色板字典，所有 `DynamicResource` 随之重新解析；
  之所以不用改写画笔颜色，是因为 WPF 在模板密封后会冻结画刷，就地改色对已实例化的控件无效。
- 图标使用矢量 `Geometry`，不依赖 Segoe MDL2 等图标字体，保证在精简系统上也能正常显示。

- 连接页：左右分栏。左侧品牌区说明产品定位与零依赖特性，右侧登录卡片含服务器地址、用户名、密码、
  错误提示条与“检查程序更新”入口；记住上次地址。
- 主界面：
  - 顶部工具栏：刷新、拉取、推送、分支、提交、克隆；右侧显示当前用户、设置与退出登录。
  - 左栏（上行）：服务器仓库列表，含我的权限级别；支持双击直接克隆。
  - 左栏（下行）：本地已克隆仓库，含父目录摘要；支持打开目录与从列表移除。
  - 中栏标签页：
    - 工作区：变更列表（A/M/D/R/! 语义色标记 + 文件名/目录两行式 + 已暂存徽章）、
      全部暂存/取消全部、提交信息输入与提交按钮。
    - 历史：提交列表（作者首字头像 + 短 SHA）与下方三栏提交详情——左栏提交信息（信息、作者、时间、SHA、
      变更文件数与增删统计），中栏变更文件（A/M/D/R 语义色标记 + 文件名/目录 + 该文件增删行数），
      右栏该文件的文本差异（虚拟化逐行渲染，新增行 + 号与淡绿底，删除行 - 号与淡红底，行首单列行号：
      新增/上下文行显示新文件行号，删除行显示旧文件行号）。
      差异只按选中的文件按需读取，避免一次渲染整份提交补丁。
    - 分支：本地分支列表含领先/落后计数，双击切换、新建分支。
    - 服务器：服务端信息（地址、版本、SSH 通道、最低客户端）、仓库成员与保护分支、
      最近审计（仅管理员可见，非管理员不请求该接口）。
  - 右栏：当前分支与同步状态、仓库概览统计（待提交/已暂存/提交数/分支数）、
    服务器仓库克隆地址与克隆入口、远端地址修复入口、Git 进度条与最近一次操作文本。
  - 状态栏：状态点 + 最近一次操作结果、刷新时间。
- 设置对话框：Git 身份、工具路径与 SSH 密钥、运行日志、程序更新。
- 分支、改密等对话框与主界面共用同一套主题资源。

### 9.2 核心流程

**登录**

1. 规范化服务器地址，补全 `http://` 与默认端口 5100。
2. 调用 `/api/auth/login`。
3. JWT 使用 DPAPI 加密后保存到 `%APPDATA%\LanGit\session.bin`。
4. 保存服务器信息与 SSH 端口；校验 `minClientVersion`。
5. `mustChangePassword=true` 时强制进入改密页，改密成功前不加载仓库列表。

**首次密钥（不依赖 ssh-keygen）**

1. 检查 `%USERPROFILE%\.ssh\lanssh_rsa` 与 `.pub`。
2. 不存在则用 .NET RSA 生成 3072 位密钥：
   - 私钥写为 PKCS#1 PEM（`BEGIN RSA PRIVATE KEY`），文件 ACL 仅当前用户可读。
   - 公钥写为 OpenSSH 格式 `ssh-rsa <base64> <user>@<machine>`。
3. 上传公钥到 `/api/me/keys`，标题使用计算机名。
4. 服务端返回指纹，客户端展示。
5. M0 必须验证三件事：libssh2 能读取该 PEM、捆绑的 libssh2 ≥ 1.11.0、在 OpenSSH 8.8+ 默认 `PubkeyAcceptedAlgorithms` 下 RSA-SHA2 认证成功。
6. PEM 解析失败时回退 BouncyCastle 写 OpenSSH 私钥格式；但签名算法协商失败是另一个问题，只能升级原生库、换 OpenSSL 后端构建，或临时在服务端放行 `ssh-rsa`（ADR-009，最后手段）。

**克隆**

1. 选择本地目录，默认 `%USERPROFILE%\source\repos\<仓库名>`。
2. 组合 SSH 地址，调用 LibGit2Sharp `Repository.Clone`。
3. 显示进度；成功后加入本地仓库列表。

**提交**

1. 读取 `RetrieveStatus`，分类暂存、未暂存、未跟踪。
2. 暂存/取消暂存调用 `Commands.Stage` / `Commands.Unstage`。
3. 提交使用 `repo.Commit`，作者信息取本地设置，默认来自账号资料。

**拉取**

1. 拉取前检查工作区；有未提交变更时阻断，提示“提交 / 丢弃 / 取消”，一期不做自动 stash。
2. 记录 `prePullHead`；调用 `Commands.Pull(repo, signature, options)`，默认合并策略。
3. 冲突时列出冲突文件，提供“打开所在文件夹”和“中止合并”。
4. “中止合并”仅在拉取前工作区干净时可用：`Reset(ResetMode.Hard, prePullHead)`；否则禁用并提示手工解决，避免丢失未提交内容。
5. 领先/落后计数在打开仓库、手动刷新、拉取/推送后更新；一期不做后台定时 fetch，失败静默并在状态栏提示。

**分支切换**

1. 工作区有未提交变更时阻断切换，提示“提交 / 丢弃 / 取消”；一期不自动 stash。
2. 切换成功后刷新历史与领先/落后计数；切换失败保持原分支并展示 Git 错误。

**推送**

1. 空仓库首推必须包含 `DefaultBranch`（默认 `main`），否则服务端整单拒绝；客户端在首推前提示。
2. 取当前分支；无上游则设置上游到 `origin/<branch>`。
3. `repo.Network.Push`，显示进度。
4. 失败时解析 stderr：无权限、保护分支、非快进、hooks 缺失、连接失败，分别给出中文提示。

### 9.3 Git 操作要点

- 每个打开的仓库持有一个 `Repository` 实例，切换仓库时释放。
- 所有 Git 操作放到后台线程，UI 线程只接收进度与结果；同一仓库的操作串行化。
- 本地状态、暂存、提交、历史与差异使用 LibGit2Sharp；网络操作（clone/fetch/pull/push）走随客户端安装包携带的 MinGit（`git.exe` 与 `ssh.exe`），目标机无需另装 Git 或 OpenSSH。
- SSH 凭据通过 `GIT_SSH_COMMAND` 注入客户端托管的 RSA 私钥、`IdentitiesOnly`、`BatchMode` 与 known_hosts，用户名为服务端配置的 SSH 账户。
- 主机校验：`StrictHostKeyChecking=yes`，只信任 `%APPDATA%\LanGit\known_hosts`。
  - 首次连接用临时 known_hosts 读取主机密钥，展示 SHA256 指纹，用户确认后写入正式记录。
  - 指纹变化时阻断连接；用户需核实服务器身份后在设置页清除已信任主机指纹再重新确认。
- 进度回调用于克隆/推送进度条，避免界面假死。
- 对 `Repository.IsValid` 做本地仓库校验，防止用户选错目录。

### 9.4 错误与冲突处理

| 场景 | 客户端表现 |
|---|---|
| 用户名密码错误 | 登录页提示，不清空输入 |
| 强制改密 | 登录后直接进入改密页，改密前不加载仓库 |
| JWT 过期或被吊销 | 自动跳转登录页，保留服务器地址 |
| 无仓库权限 | 仓库不出现在列表；直接访问返回 403 |
| 本地仓库已配置 GitHub 远端 | 顶栏出现 GitHub 按钮，点击在浏览器打开仓库主页；禁用“发布到服务器”，仍可拉取/推送该 GitHub 远端 |
| 本地仓库尚未配置远端 | “发布到服务器”可用：服务端建仓 → 本地新增远端 → 推送全部本地分支 |
| 本地仓库无提交 | 拒绝发布并提示先提交 |
| SSH 权限拒绝 | 展示服务端 `remote:` 原文 |
| 保护分支拒绝 | 展示拒绝原因与目标分支；整单推送失败 |
| 非快进 | 提示先拉取，提供“立即拉取”按钮 |
| 合并冲突 | 冲突文件列表 + 外部工具 + 中止合并（仅干净起点） |
| 仓库维护/删除中 | 提示 `repo.locked` / `repo.deleting`，禁止操作 |
| hooks 缺失 | 展示“仓库保护组件缺失，请联系管理员修复” |
| 网络不可达 | 提示检查地址、端口与防火墙 |
| 客户端版本过低 | 提示升级，并给出服务器要求的最低版本 |
| 客户端版本高于服务端 | 允许登录，提示部分功能可能不可用 |
| 服务器地址/SSH 端口变化 | 右栏提供“修复服务器远端地址”，按当前连接地址重写同名服务器仓库的 remote |
| 首次连接主机指纹 | 展示服务器 SSH 主机 SHA256 指纹，用户确认后写入客户端 known_hosts |
| 主机指纹变化 | 阻断连接并提示；核实服务器身份后可在设置页清除已信任主机指纹 |

### 9.5 本地配置与安全

- 本地配置：`%APPDATA%\LanGit\studio.json`，保存服务器配置、本地仓库路径、Git 身份、外部工具路径。
- JWT 使用 DPAPI `CurrentUser` 作用域加密，不落明文。
- 私钥保存在用户 `.ssh` 目录，客户端不复制、不上传私钥；私钥文件 ACL 仅当前用户可读。
- 公钥上传只发送公钥内容；服务端计算并返回指纹。
- `known_hosts` 只保存主机、端口与 SHA256 指纹，不保存密钥。
- 一期私钥为空口令，属已接受风险：笔记本失窃即可用该私钥推送；二期支持口令或 DPAPI 包装。

### 9.6 能力边界

| 能力 | 一期 | 说明 |
|---|---|---|
| Git LFS | 不支持 | 仓库中若含 LFS 指针，按普通文件处理 |
| 浅克隆 | 不支持 | 二期评估 LibGit2Sharp 深度参数 |
| 子模块 | 不完整 | 不提供递归更新 UI |
| 工作树（worktree） | 不支持 | 单工作目录 |
| 仓库维护 | 服务端 | Studio 不执行 `git gc` |
| 标签 | 只读展示 | 一期不提供标签管理 |
| GitHub 远端 | 识别与跳转 | 只识别 `github.com`；不代管 GitHub 凭据，沿用本机 Git 的 ssh-agent/凭据管理器 |
| 发布已有本地仓库 | 支持 | 服务端无同名仓库时由客户端建仓并推送全部本地分支 |

## 10. 发布与部署

### 10.1 csproj 关键配置

**LanGit.Server.csproj**

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <UseWPF>true</UseWPF>
    <UseWindowsForms>true</UseWindowsForms>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <ApplicationManifest>app.manifest</ApplicationManifest>
    <PublishSingleFile>true</PublishSingleFile>
    <SelfContained>true</SelfContained>
    <RuntimeIdentifier>win-x64</RuntimeIdentifier>
    <IncludeNativeLibrariesForSelfExtract>true</IncludeNativeLibrariesForSelfExtract>
    <PublishTrimmed>false</PublishTrimmed>
    <EnableCompressionInSingleFile>false</EnableCompressionInSingleFile>
  </PropertyGroup>
  <ItemGroup>
    <FrameworkReference Include="Microsoft.AspNetCore.App" />
  </ItemGroup>
</Project>
```

**LanGit.Agent.csproj**

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <ApplicationManifest>app.manifest</ApplicationManifest>
    <PublishSingleFile>true</PublishSingleFile>
    <SelfContained>true</SelfContained>
    <RuntimeIdentifier>win-x64</RuntimeIdentifier>
    <IncludeNativeLibrariesForSelfExtract>true</IncludeNativeLibrariesForSelfExtract>
    <PublishTrimmed>false</PublishTrimmed>
    <EnableCompressionInSingleFile>false</EnableCompressionInSingleFile>
  </PropertyGroup>
</Project>
```

**要点**

- `PublishTrimmed=false`：WPF 不支持裁剪；Agent 也保守关闭，避免 SQLite 反射问题。
- `IncludeNativeLibrariesForSelfExtract=true`：覆盖 WPF、LibGit2Sharp 与 SQLite 原生库。
- 关闭单文件压缩，降低 Agent 每次启动的解压开销。
- 不使用 `appsettings.json` 作为运行配置；统一读 `%ProgramData%\LanGit` 下的文件。
- Server 的 `app.manifest` 设置 `requireAdministrator`；Agent 设置 `asInvoker`。
- Studio 使用与 Server 相同的单文件属性，不需要 `FrameworkReference` 与管理员清单。

### 10.2 发布命令

```powershell
pwsh .\installer\build.ps1 -Version <版本>
```

`build.ps1` 先 `dotnet publish` 三个入口项目到 `dist\`，再用同一份 `installer\LanGit.iss` 以
`/DMyTarget=server` 与 `/DMyTarget=client` 各编译一次，产出两个独立安装包。

分发结构：

```text
LanGit-Server/
├── LanGit.Server.exe
└── LanGit.Agent.exe
LanGit-Studio/
└── LanGit.Studio.exe
installer/
├── LanGit-Server-Setup-<版本>.exe   ← 只含服务器端
├── LanGit-Client-Setup-<版本>.exe   ← 只含客户端
└── SHA256SUMS.txt                   ← 两行，两个安装包各一行
```

Agent 是内部辅助程序，不是用户入口；Server 与 Agent 必须放在同一目录。

**为什么拆成两个安装包**

- 程序内更新直接读 GitHub Releases 下载安装包；整包里客户端与服务端各占一半，
  只升一半的机器要白下载另一组件（整包约 126 MB，服务器端包约 84 MB；客户端包内置 MinGit，体积相应增加）。
- 拆包后 Server 只下载 `LanGit-Server-Setup-*`，Studio 只下载 `LanGit-Client-Setup-*`。
- 两个包共用同一个 `AppId`、装到同一目录（`{autopf}\LanGit`），因此可以先装一个再追加另一个，
  卸载信息仍只有一份，卸载会同时删掉两个组件的文件。
- 两个包都不定义 `[Components]`：单组件包不需要选择页。旧客户端启动安装包时仍会传
  `/COMPONENTS=server|client`，未定义组件时该参数被忽略；若定义了组件，参数与组件名不匹配
  会导致一个文件都不装。
- 包名由组件前缀区分，更新检查按前缀挑资产；旧版整合包名 `LanGit-Setup-*` 仅作为兜底兼容保留。

发布附加要求：

- 三个 exe 使用 Authenticode 证书签名，降低 SmartScreen/杀软拦截；未签名时在分发说明中标注风险。
- 锁定并记录原生依赖版本：LibGit2Sharp.NativeBinaries 中的 libgit2、libssh2 版本必须写入发布清单，M0 核对已知漏洞与 RSA-SHA2 支持。
- 发布产物记录 SHA256，升级前校验。

### 10.3 服务器首次部署

1. 安装 OpenSSH Server：

```powershell
Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0
Start-Service sshd
Set-Service sshd -StartupType Automatic
```

2. 安装 Git for Windows（2.35.2+），确保 `git.exe` 可用。
3. 运行 `LanGit-Server-Setup-<版本>.exe`（只含 `LanGit.Server.exe` 与 `LanGit.Agent.exe`，
   默认装到 `C:\Program Files\LanGit\`）。
4. 从开始菜单以管理员身份运行 Server，按向导完成配置。
5. 在设置页复制示例克隆地址，发给团队成员；或直接在 Studio 中登录。

离线内网注意：

- `Add-WindowsCapability` 依赖 Windows Update 或本地 FoD 源；无外网时需提前导入 OpenSSH Server 的 FoD 包，或由管理员手工预装。
- Git for Windows 安装包建议随服务器分发包提供，避免内网无法下载。
- 安装完成后用 `ssh -V` 与 `git --version` 记录实际版本，低于 2.35.2 直接阻断。

### 10.4 客户端部署

1. 将 `LanGit-Client-Setup-<版本>.exe` 发给成员（含 `LanGit.Studio.exe` 与内置 MinGit），
   双击安装后从开始菜单运行；也可以直接分发 `LanGit.Studio.exe` 单文件。
2. 输入服务器地址、账号密码。
3. 首次克隆时自动生成并上传 SSH 公钥，不依赖 `ssh-keygen`。
4. 无需安装 .NET、Git、OpenSSH Client。

### 10.5 升级、回滚与备份

**升级**

1. 停止 Server；必要时停止 `sshd` 防止推送。
2. 用 `VACUUM INTO` 备份数据库，并复制 `config\` 与 `repos\`。
3. 运行 `LanGit-Server-Setup-<版本>.exe` 覆盖安装（或在 Server“设置 → 程序更新”里下载安装），
   替换 `LanGit.Server.exe` 与 `LanGit.Agent.exe`；客户端用 `LanGit-Client-Setup-<版本>.exe`
   或 Studio 内的更新入口，两者互不影响、各自只下载自己的包。
4. 启动 Server，自动执行迁移；失败则不启动 API，按提示恢复备份。
5. 校验 `authorized_keys`、hooks、`sshd` 配置。

**回滚**

- EF Core 迁移按向前迁移设计；回滚 = 恢复升级前的数据库与旧版 exe。
- `/api/system/info` 返回 `apiVersion` 与 `minClientVersion`；客户端版本低于下限时阻断并提示升级。

**备份**

- WAL 模式下不能直接复制 `.db` 文件；使用 `VACUUM INTO` 或 SQLite 备份 API。
- 仓库目录在停止 `sshd` 后复制；或在每个仓库执行 `git bundle --all`。
- 仓库根目录可能已被迁移：以 `config.json` 的 `reposRoot` 与数据库各仓库的 `DiskPath` 为准备份，不能默认还在 `repos\` 下。
- `data\spool\` 必须一并备份，避免故障期间未入库的审计丢失。
- `secrets.dat` 受 DPAPI 机器绑定：恢复到新机器后需重新生成 JWT 密钥并重置密码，文档必须写明。
- 回收目录保留 30 天；恢复步骤：停止 Server → 把 `trash\<repo>-<timestamp>.git` 移回 `repos\<name>.git` → 重新插入仓库记录与成员/保护规则 → 启动 Server 并运行 hooks 修复。一期不提供图形化恢复，文档必须给出命令级步骤。

### 10.6 端口、绑定与防火墙

| 项 | 默认值 | 说明 |
|---|---|---|
| API 端口 | 5100/TCP | 设置页可改，改后需同步防火墙与客户端地址 |
| API 绑定 | `0.0.0.0` | 可改为指定网卡地址 |
| SSH 端口 | 22/TCP | 复用现有 OpenSSH；可改 |
| 防火墙范围 | `LocalSubnet` | API 与 SSH 默认只允许局域网 |

注意：任务计划是“登录时运行”。服务器重启后若无人登录，API 不可用；`sshd` 作为服务仍运行，SSH 推送不受影响。需要无人值守时启用二期 `--headless`。

### 10.7 卸载与残留清理

1. 停止并删除 LanGit 的任务计划项。
2. 退出 Server，停止 API；需要彻底清理时停止 `sshd`。
3. 删除 `sshd_config` 中的 `# BEGIN LanGit` / `# END LanGit` 托管块，重启 `sshd`。
4. 删除防火墙规则（API 端口、SSH 端口）。
5. 备份后删除 `%ProgramData%\LanGit\`；如需保留仓库，先复制 `repos\`。
6. 删除 `C:\Users\lanssh` 与本地用户 `lanssh`（可选，确认没有其他用途）。
7. 清理客户端 `%APPDATA%\LanGit\` 与本地 `.ssh` 中的 LanGit 密钥。

## 11. 里程碑与验收

### M0 技术验证

- Server WPF 进程内托管 Kestrel，单文件发布可运行。
- Agent 以 `lanssh` 身份由 `sshd` 启动，标准流为原始字节，退出码正确回传。
- 手工配置 `authorized_keys` 强制命令、ACL、外置 hooks，完成真实 SSH 克隆与推送。
- `authorized_keys` 与 hooks 对 `lanssh` 只读；`config\` 对 `lanssh` 不可读。
- 记录 LibGit2Sharp.NativeBinaries 的 libgit2/libssh2 版本：libssh2 必须 ≥ 1.11.0（WinCNG 的 RSA-SHA2），libgit2 使用含最新安全修复的版本。
- 在 OpenSSH 8.8+ 默认 `PubkeyAcceptedAlgorithms` 下，用托管生成的 RSA PEM 完成克隆与推送；失败时按 ADR-009 选择升级原生库、换 OpenSSL 后端或临时放行 `ssh-rsa`。
- 分别用 `cmd.exe` 与 PowerShell 作为 `sshd` DefaultShell，验证 wrapper 的退出码、stderr 与二进制流。
- 验收指标：Agent 冷启动 < 2s，热启动单次 < 150ms；以上全部通过。若不通过，回退方案为调整 Agent 发布形态或密钥格式，而不是回到单 exe。

### M1 服务端基础

- EF Core 模型、迁移、配置、日志、`secrets.dat`。
- 首次配置向导与“重新应用 SSH 配置”。
- 用户、仓库、公钥、成员的增删改查界面；公钥吊销为软删除，Admin 吊销不可复活。
- `authorized_keys` 全量生成与公钥上传接口；用户停用与 key 停用双重过滤。
- 最后管理员保护、首登强制改密、登录锁定、仓库名大小写归一。
- 验收：全新机器从零完成配置；新增/吊销公钥后 SSH 行为立即变化；吊销公钥重传被拒；最后一个 Admin 无法停用/降级；API 列表接口在 200 仓库/50 用户下 p95 < 300ms。

### M2 SSH 通道与权限审计

- Agent 权限判定、路径校验、环境变量白名单、hooks 路径覆盖、fail-closed 前置检查。
- `pre-receive` 整单原子保护（含保护分支新建规则、quarantine 快进判定、权限重查）与 `post-receive` 审计 + spool。
- 仓库状态机：`Maintaining` 拒写、`Deleting` 拒读写；维护任务强制加锁。
- 服务端审计页面与管理操作审计。
- 验收：权限矩阵逐项通过；混合推送整单拒绝且列出全部违规 ref；hooks 缺失时推送失败；推送额外延迟 p95 < 500ms；正常路径审计即时 100%，注入数据库故障后经 spool 补录达到 100%。

### M3 客户端核心流程

- 登录、密钥、克隆、打开、状态、暂存、提交、历史、分支、拉取、推送。
- 脏工作区阻断拉取/切换分支；中止合并仅在干净起点可用；空仓首推提示默认分支。
- 验收：两个客户端并发推送、保护分支拒绝、非快进提示、冲突提示均符合预期；克隆吞吐不低于同网络原生 Git 的 80%。

### M4 打包与端到端验收

- 托盘、自启、日志页、错误提示打磨。
- 干净 Windows 机器上的单文件验证；Authenticode 签名与 SmartScreen 信任步骤。
- 部署、卸载、备份恢复与使用文档。
- 验收：无 .NET、无 Git、无 OpenSSH Client 的客户端完成完整流程；服务端重启后配置、hooks 与托盘自启自动恢复。

## 12. 测试策略

### 12.1 单元测试

项目：`LanGit.Core.Tests`。

- 仓库名规范化与路径穿越：`..`、`/`、`\`、UNC、`CON.git`、`NUL.txt`、`COM1.backup`、结尾 `.`/空格、超长名、大小写。
- `SSH_ORIGINAL_COMMAND` 恶意语料：分号、反引号、单双引号变体、`..\`、大小写命令、多个路径参数。
- 环境变量伪造：继承的 `LAN_GIT_*`、`GIT_CONFIG_*`、`GIT_CONFIG_PARAMETERS` 必须被丢弃或覆盖。
- 公钥解析、规范化、SHA256 指纹计算、软删除/复活规则。
- 权限判定纯函数：角色 × 成员级别 × 操作。
- 保护分支判定：空仓首推、非空仓新建保护分支、快进、强推、删除、Admin 绕过。
- JWT `TokenVersion` 校验、停用用户、强制改密、最后管理员保护。
- 错误码映射与分页参数校验。

### 12.2 集成测试

项目：`LanGit.Server.Tests`。

- EF Core 迁移建表后，Core 的轻量 SQL 能正确读写同一套表；表名/列名漂移必须被测试发现。
- `RepoMembers`、`ProtectedBranches`、`Users.UserName`（NOCASE）、`Repositories.Name`（NOCASE）、`SshKeys.Fingerprint` 唯一约束。
- 公钥软删除、Admin 吊销不可复活、用户自删可重传、每用户 10 把上限。
- 最后管理员保护、首登强制改密、登录限流与指数退避。
- 审计写入、spool 补录去重、管理操作审计。
- API 鉴权：匿名、普通用户、Admin、停用用户、旧 Token、强制改密。
- ACL 断言：`lanssh` 不能写 `authorized_keys` 与 hooks（在测试机上用 `icacls` 查询）。
- Agent 参数解析：合法/非法 `SSH_ORIGINAL_COMMAND`。
- `pre-receive`：逐场景验证空仓首推、保护分支新建/快进/强推/删除、quarantine 对象可见性、整单拒绝与审计。

### 12.3 端到端测试

脚本化 Windows 测试机：

1. 安装 OpenSSH Server 与 Git for Windows。
2. 启动 Server，向导配置。
3. 创建用户、仓库、成员、保护分支。
4. 用 Studio 或脚本生成密钥、克隆、推送。
5. 覆盖：非成员克隆失败、ReadOnly 推送失败、Write 推保护分支失败、Maintainer 快进成功、Admin 强推成功、吊销公钥后失败、停用用户 Token 失效、最后管理员不可停用。
6. 并发与故障注入：同仓双推、推送中删仓/维护、authorized_keys 重建中认证、secrets 写入中登录、hooks 目录缺失（必须 fail-closed）、数据库锁死、磁盘满、`sshd` 停止。
7. OpenSSH 版本矩阵：8.1 / 8.6 / 9.x × 默认 `PubkeyAcceptedAlgorithms` × 实际捆绑 libssh2 版本，覆盖 `cmd.exe` 与 PowerShell 两种 DefaultShell。
8. 升级/回滚演练：迁移前备份、`VACUUM INTO` 恢复、换机 DPAPI 重置、旧客户端连接新服务端。
9. 校验审计条目、Server 日志、Agent 日志。

### 12.4 性能与容量测试

- 推送额外延迟：ssh-shell + `pre-receive` + `post-receive` 的总耗时，以及每个保护 ref 的 `git merge-base` 开销。
- API 列表与审计查询在 200 仓库、50 用户、10 万审计行下的 p50/p95。
- 1GB 仓库克隆吞吐与原生 Git 对比。
- 统计刷新与 `git gc` 对 UI、API、推送的影响。
- SLO 测量需注明 Windows Defender 开启/关闭状态；杀软扫描单文件解压会显著影响冷启动。

## 13. SLO 与容量

| 指标 | 目标 | 测量方式 |
|---|---|---|
| 推送额外延迟 | 热启动 p95 < 500ms | Agent 日志记录各阶段耗时 |
| Agent 冷启动 | 首次 < 2s | 测试机首次 push |
| API 列表 p95 | < 300ms（200 仓库/50 用户） | 压测脚本 |
| 审计查询 p95 | < 500ms（10 万行） | 压测脚本 |
| 克隆吞吐 | ≥ 原生 Git 的 80% | 同网络对比 |
| 仪表盘首屏 | < 1s（缓存数据） | 手动与自动化计时 |
| 容量目标 | 50 用户、200 仓库、10 万审计行 | 设计目标，超出后评估分页与归档 |

说明：推送额外延迟包含 ssh-shell、`pre-receive`（含每个保护 ref 的 `git merge-base`）、`post-receive` 与 spool 写入；冷启动受单文件解压与杀软扫描影响，单独统计。审计 spool 补录延迟目标为 1 分钟内。

统计值与容量是设计目标，不是硬性上限；超过后优先做归档、索引与缓存。

## 14. 风险与技术验证清单

| 风险 | 影响 | 应对 | 验证节点 |
|---|---|---|---|
| `authorized_keys` ACL 与 `StrictModes` 不兼容 | 无法登录 | 文件属主 `lanssh`、仅读权限；M0 实测 | M0 |
| Windows OpenSSH `command=` 引号问题 | 强制命令不执行 | 无空格 wrapper + 全量生成 | M0 |
| Git “dubious ownership” | 推送失败 | `lanssh` 配置 `safe.directory=*`；Git 2.35.2+ | M0 |
| libssh2 < 1.11.0 不支持 WinCNG 的 RSA-SHA2，OpenSSH 8.8+ 默认禁用 `ssh-rsa` | 客户端无法克隆/推送 | M0 核对捆绑 libssh2 版本；升级原生库、换 OpenSSL 后端，或临时放行 `ssh-rsa`（ADR-009） | M0 |
| 托管 RSA PEM 格式不被 libssh2 接受 | 客户端无法克隆 | M0 实测；回退 BouncyCastle OpenSSH 格式 | M0 |
| SSH 主机指纹首次连接被自动信任 | 中间人风险 | `StrictHostKeyChecking=yes`；首次连接展示 SHA256 指纹并要求用户确认；提供清除已知主机入口 | M0 |
| `sshd` DefaultShell 为 PowerShell | wrapper 退出码/stderr 失真 | 检测并生成 `.ps1` wrapper 或改回 `cmd.exe`；双壳测试 | M0 |
| WPF + ASP.NET Core 单文件发布异常 | 目标机无法启动 | 干净虚拟机验证；保留非单文件回退 | M0 |
| Agent 单文件冷启动慢 | 首次推送延迟 | 关闭压缩；热启动缓存；SLO 监控 | M0 |
| hooks 缺失或目录不可见导致静默绕过 | 保护/审计失效 | 传输层 fail-closed；建仓先 hooks 后入库；巡检修复 | M2 |
| SQLite 并发写冲突 | 审计丢失或延迟 | WAL + busy timeout；spool 补录；审计失败不阻塞 push | M2 |
| 仓库大小写/保留名导致 DB 与 NTFS 不一致 | 建仓撞车或路径错乱 | `COLLATE NOCASE` + 词干保留名 + 结尾点/空格校验 | M1 |
| 统计刷新扫描大仓库耗时 | UI/API 抖动 | 后台线程 + 10 分钟缓存 + 手动刷新 | M3 |
| DPAPI 机器绑定 | 换机后密码与 Token 失效 | 备份文档写明恢复步骤；提供重置入口 | M4 |
| Server 以管理员运行且暴露 API | 安全风险 | 仅局域网、JWT、TokenVersion、速率限制 | M1 |
| 审计可被 `lanssh` 篡改 | 审计可信度下降 | 限定写路径与格式；spool 只保证可靠不保证防篡改；完全防篡改列为二期 | M2 |
| 仓库维护/删除与推送并发 | 对象损坏或删除失败 | `State` 状态机强制拒绝新会话；删除失败保持 `Deleting` 重试 | M4 |
| Authenticode/SmartScreen/AV 拦截单文件 | 分发摩擦、冷启动变慢 | 签名；文档说明信任步骤；SLO 记录 AV 状态 | M4 |

## 15. 待定事项

以下项已有默认方案，实施前可再确认：

| 事项 | 默认方案 |
|---|---|
| Developer 能否自建仓库 | 不能，仅 Admin 建仓 |
| 只读角色的范围 | 全局角色 + 仓库成员，成员级别最多 Read |
| 客户端私钥口令 | 一期空口令，二期开放输入 |
| 服务器 HTTPS | 一期局域网 HTTP，二期可选自签证书 |
| 多服务器配置 | 一期单服务器，二期多配置 |
| 审计保留 | 一期永久保留，二期加清理策略 |
| 仓库重命名/归档 | 二期 |
| Git LFS / 浅克隆 / 子模块 | 一期不支持 |
| 维护锁 | 维护与删除必须通过 `State` 强制阻断新会话，不再“可选” |
| 服务端 Git 依赖 | 一期要求安装 Git for Windows；二期评估随附 MinGit 以消除前置安装 |
| 无人值守运行 | 一期任务计划登录时启动；二期 `--headless` 服务模式 |
| 回收站恢复 | 一期提供命令级恢复文档；二期提供 UI 恢复 |
| 代码签名 | 发布流程要求 Authenticode；证书采购与保管另行确认 |

## 附录 A. 目录布局

```text
%ProgramData%\LanGit\
├── config\
│   ├── config.json              端口、路径、SSH 账户、Git 路径
│   └── secrets.dat              DPAPI：JWT 密钥、密码哈希
├── data\
│   ├── lanssh.db                SQLite 主库
│   ├── spool\                   未入库审计 JSONL
│   ├── locks\                   每仓库会话锁
│   └── logs\
│       └── agent-YYYYMMDD.log    Agent 日志（lanssh 可写）
├── runtime\
│   ├── ssh-shell.cmd            强制命令中转
│   └── agent.json               Agent 可读的路径配置
├── hooks\
│   └── <repoId>\
│       ├── pre-receive
│       └── post-receive
├── repos\                       默认仓库根目录（可由 config.json 的 reposRoot 改到其他磁盘）
│   └── <repoName>.git
├── logs\
│   └── （旧版 Server 按天日志，新版本进程日志移到 exe 同级 logs）
├── backup\
│   └── pre-upgrade-<version>.db
└── trash\
    └── <repoName>-<timestamp>.git
```

## 附录 B. 默认值与端口

| 项 | 默认值 |
|---|---|
| API 端口 | 5100 |
| API 绑定 | `0.0.0.0` |
| SSH 端口 | 22 |
| SSH 账户 | `lanssh` |
| 默认分支 | `main` |
| JWT 有效期 | 12 小时 |
| 登录限流 | 单 IP 20 次 / 5 分钟；单账号指数退避 1s→10s；内存计数 |
| 公钥上限 | 每用户 10 把启用公钥 |
| 统计刷新 | 10 分钟 |
| 审计 spool 扫描 | 1 分钟 |
| 进程日志保留 | 7 天（Server/Studio 每次启动清理） |
| Agent 日志上限 | 单日 10MB |
| 回收目录保留 | 30 天 |
| 仓库名规则 | `^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$`，大小写不敏感，结尾不得为点/空格，词干不得为设备名 |
| 仓库存储根目录 | `%ProgramData%\LanGit\repos`，可在设置页改到其他磁盘并迁移 |
| 单页上限 | 100 |

## 附录 C. ADR 索引

| ADR | 决策 | 被否决方案与原因 |
|---|---|---|
| ADR-001 | 拆分 Server 与 Agent | 单 exe：`requireAdministrator` 与 `lanssh` 冲突；每用户独立 Windows 账户：运维重、需建账户 |
| ADR-002 | SSH 传输 | Smart HTTP：需自实现协议端点与流式处理，偏离复用成熟通道 |
| ADR-003 | Server 内置 WPF 管理界面 | Web 管理台：多一套前端；独立 Admin：多一个程序且职责重叠 |
| ADR-004 | Server 用 EF Core，Agent 用轻量 SQLite | Agent 也用 EF Core：每次 push 启动开销大；纯 Dapper：迁移与开发效率低 |
| ADR-005 | 客户端托管生成 RSA 密钥 | 依赖 `ssh-keygen`：破坏客户端零依赖目标 |
| ADR-006 | hooks 外置于仓库 + `GIT_CONFIG_*` 覆盖 | 仓库内 hooks：`lanssh` 可写，保护规则可被绕过 |
| ADR-007 | 凭据放 `secrets.dat` | 凭据放 SQLite：`lanssh` 可读，存在伪造 Token 风险 |
| ADR-008 | `pre-receive` 整单原子拒绝 | `update` per-ref：混合推送部分成功、语义费解、N 个 ref 启动 N 次 Agent |
| ADR-009 | RSA 3072 + 托管 PEM，M0 核对 libssh2 ≥ 1.11.0 | ed25519/ECDSA 在 Windows 原生 libssh2 后端支持不完整；依赖 `ssh-rsa`（SHA-1）会被 OpenSSH 8.8+ 默认拒绝 |
| ADR-010 | 审计先写 spool 再入库 | 只写数据库：故障时审计丢失，与“100% 一致”验收矛盾 |
| ADR-011 | 仓库 `State` 状态机（Active/Maintaining/Deleting） | 仅用错误码无字段支撑：维护/删除与推送存在竞态 |
