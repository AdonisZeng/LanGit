using System.Diagnostics;
using System.Globalization;
using System.Text;
using LanGit.Core.Constants;
using LanGit.Core.Paths;
using LanGit.Server.Infrastructure;

namespace LanGit.Server.Services;

/// <summary>
/// SSH 配置应用结果。Success 表示关键步骤全部成功，Messages 含逐项说明。
/// </summary>
public sealed record SshApplyResult(bool Success, IReadOnlyList<string> Messages);

/// <summary>
/// SSH 通道基础设施维护：专用账户、目录与 ACL、agent.json、wrapper、
/// authorized_keys、sshd 托管块、防火墙与开机自启。
/// 所有步骤幂等，可重复执行修复差异。
/// </summary>
public sealed class SshConfigService
{
    private readonly SettingsService _settings;
    private readonly SshKeyService _sshKeys;
    private readonly LanPaths _paths;

    /// <summary>最近一次账户创建失败的原因，供界面与日志使用。</summary>
    private string _localUserError = string.Empty;

    /// <summary>账户存在性探测缓存，避免健康检查频繁启动 PowerShell。</summary>
    private (string UserName, bool Present, DateTime CheckedAt)? _accountProbeCache;

    /// <summary>创建 SSH 配置服务。</summary>
    public SshConfigService(SettingsService settings, SshKeyService sshKeys)
    {
        _settings = settings;
        _sshKeys = sshKeys;
        _paths = settings.Paths;
    }

    /// <summary>应用全部 SSH 配置；任何关键步骤失败都会在结果中标记。</summary>
    public async Task<SshApplyResult> ApplyAsync(CancellationToken cancellationToken = default)
    {
        var messages = new List<string>();
        var success = true;

        void Fail(string message)
        {
            success = false;
            messages.Add("失败：" + message);
            _settings.Logger.Error(message);
        }

        void Info(string message)
        {
            messages.Add(message);
            _settings.Logger.Info(message);
        }

        try
        {
            _paths.EnsureDirectories();
            Info("运行期目录已就绪。");
        }
        catch (Exception ex)
        {
            Fail("创建目录失败：" + ex.Message);
            return new SshApplyResult(false, messages);
        }

        var gitPath = _settings.ResolveGitPath();
        if (string.IsNullOrWhiteSpace(gitPath))
        {
            Fail("未找到 git.exe，请安装 Git for Windows 2.35.2+ 并重新应用。");
        }
        else
        {
            Info("Git 路径：" + gitPath);
        }

        var user = _settings.Config.SshUser;
        var userReady = false;
        try
        {
            var state = await GetLocalUserStateAsync(user, cancellationToken).ConfigureAwait(false);
            if (state == LocalUserState.Unknown)
            {
                // 探测超时或被拦截时不能假定账户不存在，更不能盲目创建：先修环境，再重新应用。
                Fail("检测本地账户失败：PowerShell 未在限期内返回，疑似被安全软件拦截或 Server 未以管理员身份运行。已跳过账户创建。");
            }
            else if (state == LocalUserState.Present)
            {
                Info($"本地账户 {user} 已存在。");
                userReady = true;
            }
            else
            {
                var created = await CreateLocalUserAsync(user, cancellationToken).ConfigureAwait(false);
                userReady = created;
                if (created)
                {
                    Info($"已创建本地账户 {user}。");
                }
                else
                {
                    Fail("创建 SSH 账户失败：" + _localUserError);
                }
            }
        }
        catch (Exception ex)
        {
            Fail("创建 SSH 账户失败：" + ex.Message);
        }

        if (userReady)
        {
            try
            {
                EnsureUserProfile(user);
                Info($"SSH 账户目录已就绪：{LanPaths.GetUserProfilePath(user)}。");
            }
            catch (Exception ex)
            {
                // 家目录没对齐时必须停下：继续往下写 authorized_keys 会落到 sshd 不读的位置，
                // 界面却显示“配置成功”，故障被推迟到用户第一次 push 才暴露。
                userReady = false;
                Fail("创建 SSH 账户目录失败：" + ex.Message);
            }
        }
        else
        {
            Fail("SSH 通道未就绪：本地账户不可用。已跳过账户目录、.gitconfig、authorized_keys、目录 ACL 与 sshd 配置——这些步骤在账户缺失时既不生效，也会产生误导性的成功提示。");
        }

        try
        {
            var agentConfig = AgentConfig.FromPaths(_paths, gitPath, user);
            agentConfig.Save(_paths.AgentConfigPath);
            Info("agent.json 已写入。");
        }
        catch (Exception ex)
        {
            Fail("写入 agent.json 失败：" + ex.Message);
        }

        try
        {
            WriteSshShellWrapper();
            Info("ssh-shell.cmd 已写入。");
        }
        catch (Exception ex)
        {
            Fail("写入 ssh-shell.cmd 失败：" + ex.Message);
        }

        if (userReady)
        {
            try
            {
                WriteGitConfig(user);
                Info($"{user} 的 .gitconfig 已写入 safe.directory（兜底；实际生效的是 Agent 注入的 GIT_CONFIG_*）。");
            }
            catch (Exception ex)
            {
                Fail("写入 .gitconfig 失败：" + ex.Message);
            }
        }

        if (userReady)
        {
            try
            {
                await _sshKeys.RebuildAuthorizedKeysAsync(cancellationToken).ConfigureAwait(false);
                Info("authorized_keys 已重建。");
            }
            catch (Exception ex)
            {
                Fail("重建 authorized_keys 失败：" + ex.Message);
            }

            try
            {
                ApplyDirectoryAcls(user);
                Info("目录 ACL 已应用。");
            }
            catch (Exception ex)
            {
                Fail("应用目录 ACL 失败：" + ex.Message);
            }
        }

        if (userReady)
        {
            try
            {
                var sshdResult = await ApplySshdConfigAsync(user, cancellationToken).ConfigureAwait(false);
                messages.AddRange(sshdResult.Messages);
                success &= sshdResult.Success;
            }
            catch (Exception ex)
            {
                Fail("配置 sshd 失败：" + ex.Message);
            }
        }

        try
        {
            await ApplyFirewallAsync(cancellationToken).ConfigureAwait(false);
            Info("防火墙规则已就绪。");
        }
        catch (Exception ex)
        {
            messages.Add("警告：配置防火墙失败：" + ex.Message);
            _settings.Logger.Warn("配置防火墙失败：" + ex.Message);
        }

        _settings.Config.SshConfigured = success;
        _settings.Config.LastConfiguredAt = LanTime.NowText();
        await _settings.SaveConfigAsync(cancellationToken).ConfigureAwait(false);

        return new SshApplyResult(success, messages);
    }

    /// <summary>查询 sshd 运行状态与 DefaultShell 配置。</summary>
    public async Task<(bool Running, string Detail)> GetSshdStatusAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            var result = await ShellRunner.RunAsync(
                    "sc.exe",
                    new[] { "query", "sshd" },
                    10000,
                    cancellationToken)
                .ConfigureAwait(false);
            var running = result.Output.Contains("RUNNING", StringComparison.OrdinalIgnoreCase);
            var shell = GetDefaultShell();
            var detail = running ? "sshd 正在运行" : "sshd 未运行";
            if (!string.IsNullOrWhiteSpace(shell))
            {
                detail += $"；DefaultShell={shell}";
            }

            return (running, detail);
        }
        catch (Exception ex)
        {
            return (false, "无法查询 sshd：" + ex.Message);
        }
    }

    /// <summary>启用或禁用登录时以最高权限启动 Server 的计划任务。</summary>
    public async Task<(bool Success, string Message)> SetAutoStartAsync(
        bool enabled,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (enabled)
            {
                var exePath = Process.GetCurrentProcess().MainModule?.FileName;
                if (string.IsNullOrWhiteSpace(exePath))
                {
                    return (false, "无法定位当前程序路径。");
                }

                var escaped = exePath.Replace("'", "''");
                var script =
                    $"$action = New-ScheduledTaskAction -Execute '{escaped}'; " +
                    "$trigger = New-ScheduledTaskTrigger -AtLogOn; " +
                    "$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries; " +
                    "Register-ScheduledTask -TaskName 'LanGit.Server' -Action $action -Trigger $trigger " +
                    "-Settings $settings -RunLevel Highest -Force | Out-Null";
                var result = await ShellRunner.RunPowerShellAsync(script, 30000, cancellationToken)
                    .ConfigureAwait(false);
                return result.ExitCode == 0
                    ? (true, "已创建开机自启计划任务。")
                    : (false, "创建计划任务失败：" + result.Output);
            }

            var deleteResult = await ShellRunner.RunPowerShellAsync(
                    "Unregister-ScheduledTask -TaskName 'LanGit.Server' -Confirm:$false -ErrorAction SilentlyContinue",
                    30000,
                    cancellationToken)
                .ConfigureAwait(false);
            return deleteResult.ExitCode == 0
                ? (true, "已删除开机自启计划任务。")
                : (false, "删除计划任务失败：" + deleteResult.Output);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// 供健康检查使用的账户存在性探测。超时视为不可用（返回 false），
    /// 因为此时 SSH 登录同样不可靠。
    /// </summary>
    public async Task<bool> IsLocalUserPresentAsync(
        string userName,
        CancellationToken cancellationToken = default)
    {
        // 健康检查会被仪表盘反复调用，缓存 30 秒，避免每次刷新都拉起一个 PowerShell。
        if (_accountProbeCache is { } cached
            && string.Equals(cached.UserName, userName, StringComparison.OrdinalIgnoreCase)
            && DateTime.UtcNow - cached.CheckedAt < TimeSpan.FromSeconds(30))
        {
            return cached.Present;
        }

        try
        {
            var state = await GetLocalUserStateAsync(userName, cancellationToken).ConfigureAwait(false);
            var present = state == LocalUserState.Present;
            _accountProbeCache = (userName, present, DateTime.UtcNow);
            return present;
        }
        catch (Exception ex)
        {
            _settings.Logger.Warn("探测 SSH 账户失败：" + ex.Message);
            return false;
        }
    }

    /// <summary>本地账户探测结果。</summary>
    private enum LocalUserState
    {
        /// <summary>账户存在。</summary>
        Present,

        /// <summary>账户不存在。</summary>
        Missing,

        /// <summary>探测超时或无法判定；绝不能据此创建账户。</summary>
        Unknown,
    }

    /// <summary>
    /// 用 PowerShell 读取本地账户状态。超时与“不存在”严格区分：
    /// 超时返回 Unknown，调用方必须停止后续依赖账户的步骤。
    /// </summary>
    private async Task<LocalUserState> GetLocalUserStateAsync(
        string userName,
        CancellationToken cancellationToken)
    {
        var script =
            "$ErrorActionPreference = 'Stop'; " +
            "if (Get-LocalUser -Name $env:LANGIT_SSH_USER -ErrorAction SilentlyContinue) " +
            "{ 'present' } else { 'missing' }";
        var result = await RunPowerShellWithUserAsync(script, userName, 60000, cancellationToken)
            .ConfigureAwait(false);
        if (result.TimedOut)
        {
            _settings.Logger.Error("探测本地账户超时：" + result.Output);
            return LocalUserState.Unknown;
        }

        var output = result.Output;
        if (result.ExitCode == 0
            && output.Contains("present", StringComparison.OrdinalIgnoreCase)
            && !output.Contains("missing", StringComparison.OrdinalIgnoreCase))
        {
            return LocalUserState.Present;
        }

        if (result.ExitCode == 0 && output.Contains("missing", StringComparison.OrdinalIgnoreCase))
        {
            return LocalUserState.Missing;
        }

        _settings.Logger.Error("探测本地账户失败（退出码 " + result.ExitCode + "）：" + output);
        return LocalUserState.Unknown;
    }

    /// <summary>
    /// 创建本地非管理员账户。密码通过环境变量传入，不出现在命令行与日志中。
    /// 返回 true 表示账户已就绪；失败时把原因写入 <c>_localUserError</c>，绝不抛出误导性的“超时”。
    /// </summary>
    private async Task<bool> CreateLocalUserAsync(string userName, CancellationToken cancellationToken)
    {
        // 追加 aA1!，确保同时满足长度、大小写与符号要求。
        var password = PasswordHasher.GenerateTemporaryPassword(20) + "aA1!";
        var script =
            "$ErrorActionPreference = 'Stop'; " +
            "try { " +
            "if (Get-LocalUser -Name $env:LANGIT_SSH_USER -ErrorAction SilentlyContinue) { 'exists'; exit 0 }; " +
            "$secure = ConvertTo-SecureString $env:LANGIT_SSH_PASSWORD -AsPlainText -Force; " +
            "$user = New-LocalUser -Name $env:LANGIT_SSH_USER -Password $secure " +
            "-FullName 'LanGit SSH' -Description 'LanGit SSH account' " +
            "-PasswordNeverExpires -AccountNeverExpires -UserMayNotChangePassword; " +
            "$user | Out-Null; 'created' " +
            "} catch { 'error: ' + $_.Exception.Message; exit 1 }";

        var result = await RunPowerShellWithUserAsync(script, userName, 60000, cancellationToken, password)
            .ConfigureAwait(false);
        if (result.TimedOut)
        {
            _localUserError = "PowerShell 创建账户超时（疑似被安全软件拦截或未以管理员身份运行）：" + result.Output;
            _settings.Logger.Error(_localUserError);
            return false;
        }

        if (result.ExitCode != 0)
        {
            _localUserError = result.Output;
            _settings.Logger.Error("创建本地账户失败（退出码 " + result.ExitCode + "）：" + result.Output);
            return false;
        }

        // 新建账户默认属于 Users 组，不授予管理员权限。
        return true;
    }

    /// <summary>
    /// 执行带账户名（可选密码）环境变量的 PowerShell 脚本。
    /// 账户名与密码走环境变量，避免命令行转义问题与凭据泄漏到日志。
    /// </summary>
    private Task<ShellResult> RunPowerShellWithUserAsync(
        string script,
        string userName,
        int timeoutMs,
        CancellationToken cancellationToken,
        string? password = null)
    {
        var arguments = new List<string>
        {
            "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script,
        };
        var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
        {
            ["LANGIT_SSH_USER"] = userName,
        };
        if (!string.IsNullOrEmpty(password))
        {
            environment["LANGIT_SSH_PASSWORD"] = password;
        }

        return ShellRunner.RunDetailedAsync(
            "powershell.exe",
            arguments,
            timeoutMs,
            cancellationToken,
            environment);
    }

    /// <summary>
    /// 创建 SSH 账户的家目录、.ssh 与可写的 Temp。
    /// <para>
    /// 这里刻意不注册 ProfileList，也不依赖该键：<c>New-LocalUser</c> 不创建它，手工补上也会
    /// 被 ProfSvc 判为损坏并改名成 <c>&lt;SID&gt;.bak</c>（State=32768），之后每次登录都新建
    /// 临时配置文件 <c>C:\Users\TEMP*</c>，于是 <c>$HOME</c> 指向别处、<c>~/.gitconfig</c> 永远读不到。
    /// 因此本目录只承担两件事：sshd 托管块 <c>AuthorizedKeysFile</c> 的绝对路径落点，
    /// 以及 <c>safe.directory</c>/<c>core.hooksPath</c> 的兜底。真正的 Git 配置由 Agent 用
    /// <c>GIT_CONFIG_*</c> 环境注入，与 <c>$HOME</c> 无关。
    /// </para>
    /// </summary>
    private static void EnsureUserProfile(string userName)
    {
        var profile = LanPaths.GetUserProfilePath(userName);
        Directory.CreateDirectory(Path.Combine(profile, ".ssh"));
        Directory.CreateDirectory(Path.Combine(profile, "AppData", "Local", "Temp"));
    }

    /// <summary>写入强制命令 wrapper；路径含空格时由 command 的引号处理。</summary>
    private void WriteSshShellWrapper()
    {
        var agentPath = AgentLocator.FindExecutable()
                        ?? throw new FileNotFoundException(
                            "未找到 LanGit.Agent.exe，Server 与 Agent 必须位于同一目录。");
        var content =
            "@echo off\r\n" +
            $"\"{agentPath}\" --ssh-shell --key-id %1\r\n" +
            "exit /b %errorlevel%\r\n";
        File.WriteAllText(
            _paths.SshShellCmdPath,
            content,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    /// <summary>
    /// 写入 lanssh 的 .gitconfig。只保留 safe.directory，避免“dubious ownership”。
    /// <para>
    /// 这是兜底：账户没有可用配置文件时 <c>$HOME</c> 会指向 <c>C:\Users\TEMP*</c>，本文件读不到。
    /// 真正生效的是 Agent 注入的 <c>GIT_CONFIG_*</c>，这里写只是为了交互式排障时也能正常工作。
    /// </para>
    /// 不写 init.defaultBranch：建仓由 Server 执行。
    /// </summary>
    private void WriteGitConfig(string userName)
    {
        var path = Path.Combine(LanPaths.GetUserProfilePath(userName), ".gitconfig");
        File.WriteAllText(
            path,
            "[safe]\r\n\tdirectory = *\r\n",
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        RunIcacls(path, "/inheritance:r", "/grant:r", "*S-1-5-32-544:F", "*S-1-5-18:F", userName + ":R");
    }

    /// <summary>
    /// 按目录职责收紧 ACL。配置、日志、备份与回收目录对 lanssh 完全不可见；
    /// 仓库与数据目录可写；runtime 与 hooks 只读可执行。
    /// </summary>
    private void ApplyDirectoryAcls(string userName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var admin = "*S-1-5-32-544";
        var system = "*S-1-5-18";
        ApplyDirectoryAcl(_paths.ConfigDir, admin, system);
        ApplyDirectoryAcl(_paths.LogsDir, admin, system);
        ApplyDirectoryAcl(_paths.BackupDir, admin, system);
        ApplyDirectoryAcl(_paths.TrashDir, admin, system);
        ApplyDirectoryAcl(_paths.DataDir, admin, system, userName + ":(OI)(CI)M");
        ApplyDirectoryAcl(_paths.ReposDir, admin, system, userName + ":(OI)(CI)M");

        // 仓库存储位置可迁移：尚未搬完的旧位置同样要授予写权限，
        // 否则迁移过程中旧位置的仓库既不能 push 也不能被清理。
        foreach (var root in _paths.LegacyReposRoots)
        {
            ApplyDirectoryAcl(root, admin, system, userName + ":(OI)(CI)M");
        }
        ApplyDirectoryAcl(_paths.HooksDir, admin, system, userName + ":(OI)(CI)RX");
        ApplyDirectoryAcl(_paths.RuntimeDir, admin, system, userName + ":(OI)(CI)RX");

        var profile = LanPaths.GetUserProfilePath(userName);
        ApplyDirectoryAcl(Path.Combine(profile, ".ssh"), admin, system, userName + ":(OI)(CI)RX");
        ApplyDirectoryAcl(
            Path.Combine(profile, "AppData", "Local", "Temp"),
            admin,
            system,
            userName + ":(OI)(CI)M");

        var installDir = AppContext.BaseDirectory.TrimEnd('\\');
        RunIcacls(
            installDir,
            "/grant",
            userName + ":(OI)(CI)RX");

        // 程序日志现在位于 exe 同级的 logs，可能含敏感信息；
        // 安装目录上的 RX 授权会随继承落到 logs，必须显式收回，只留管理员与 SYSTEM。
        ApplyDirectoryAcl(Path.Combine(installDir, "logs"), admin, system);

        // 开发期 Agent 可能位于项目构建目录，需同样授予 lanssh 读取与执行权限。
        var agentPath = AgentLocator.FindExecutable();
        if (!string.IsNullOrWhiteSpace(agentPath))
        {
            var agentDirectory = Path.GetDirectoryName(agentPath);
            if (!string.IsNullOrWhiteSpace(agentDirectory)
                && !string.Equals(
                    Path.GetFullPath(agentDirectory).TrimEnd('\\'),
                    Path.GetFullPath(installDir).TrimEnd('\\'),
                    StringComparison.OrdinalIgnoreCase))
            {
                RunIcacls(agentDirectory, "/grant", userName + ":(OI)(CI)RX");
            }
        }
    }

    private void ApplyDirectoryAcl(string directory, params string[] grants)
    {
        Directory.CreateDirectory(directory);
        var args = new List<string> { "/inheritance:r", "/grant:r" };
        foreach (var grant in grants)
        {
            args.Add(grant.Contains(':') ? grant : grant + ":(OI)(CI)F");
        }

        RunIcacls(directory, args.ToArray());
    }

    /// <summary>
    /// 维护 sshd_config 托管块；替换整块而不是重复追加。
    /// 修改后重启 sshd，并提示这会影响现有会话。
    /// </summary>
    private async Task<(bool Success, IReadOnlyList<string> Messages)> ApplySshdConfigAsync(
        string userName,
        CancellationToken cancellationToken)
    {
        var messages = new List<string>();
        var configPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ssh",
            "sshd_config");
        if (!File.Exists(configPath))
        {
            return (false, new[] { "失败：未找到 sshd_config，请先安装 OpenSSH Server。" });
        }

        var original = await File.ReadAllTextAsync(configPath, cancellationToken).ConfigureAwait(false);

        // AuthorizedKeysFile 必须是绝对路径：sshd 默认按 ProfileList 解析家目录，
        // LanGit 创建的账户没有注册项（有也会在首次登录时被判为临时配置文件删掉），
        // 家目录会回退到 C:\Windows，公钥写到 C:\Users\<用户>\.ssh 就永远读不到。
        var authorizedKeys = SshHomeResolver.ToSshdPath(
            _paths.GetAuthorizedKeysPath(userName));
        var block =
            "# BEGIN LanGit\r\n" +
            $"Match User {userName}\r\n" +
            "    PubkeyAuthentication yes\r\n" +
            "    PasswordAuthentication no\r\n" +
            "    AllowTcpForwarding no\r\n" +
            "    AllowAgentForwarding no\r\n" +
            "    PermitTTY no\r\n" +
            "    X11Forwarding no\r\n" +
            $"    AuthorizedKeysFile {authorizedKeys}\r\n" +
            "# END LanGit\r\n";
        var portBlock =
            "# LanGit global BEGIN\r\n" +
            $"Port {_settings.Config.SshPort.ToString(CultureInfo.InvariantCulture)}\r\n" +
            "# LanGit global END\r\n";

        const string begin = "# BEGIN LanGit";
        const string end = "# END LanGit";
        // Port 是全局指令，不能放在 Match 块内部（Windows 默认 sshd_config 末尾
        // 有 Match Group administrators，会把后续指令都变成条件指令），必须单独
        // 放到文件最前面，并替换上一版留下的端口块。
        var updated = RemoveManagedBlock(
            original,
            "# LanGit global BEGIN",
            "# LanGit global END");
        // OpenSSH 的 Port 是可叠加的多值指令：原配置里若还有未注释的全局 Port，
        // 只追加新 Port 会让 sshd 同时监听新旧两个端口，必须先注释掉它们。
        updated = DisableGlobalPortDirectives(updated, out var disabledPorts);
        updated = portBlock + "\r\n" + updated.TrimStart('\r', '\n');
        updated = UpsertManagedBlock(updated, begin, end, block);

        var backup = configPath + ".lanGitBackup";
        if (!File.Exists(backup))
        {
            await File.WriteAllTextAsync(backup, original, cancellationToken).ConfigureAwait(false);
        }

        var temp = configPath + ".tmp";
        await File.WriteAllTextAsync(temp, updated, cancellationToken).ConfigureAwait(false);
        File.Move(temp, configPath, overwrite: true);
        messages.Add("sshd_config 托管块已更新，原文件备份为 sshd_config.lanGitBackup。");
        if (disabledPorts > 0)
        {
            messages.Add($"已注释 sshd_config 中原有的 {disabledPorts} 条全局 Port 指令，避免新旧端口同时监听。");
        }

        if (HasActiveIncludeDirective(updated))
        {
            messages.Add("提示：sshd_config 含 Include 指令，若包含的配置文件中另有 Port 指令，sshd 仍会同时监听该端口。");
        }

        // 重启前先校验配置：语法错误会导致 sshd 起不来，失败时立即回滚，不影响现有 SSH 服务。
        var sshdExe = await LocateSshdExecutableAsync(cancellationToken).ConfigureAwait(false);
        if (sshdExe is not null)
        {
            var test = await ShellRunner.RunAsync(
                    sshdExe,
                    new[] { "-t", "-f", configPath },
                    20000,
                    cancellationToken)
                .ConfigureAwait(false);
            if (test.ExitCode != 0)
            {
                await File.WriteAllTextAsync(configPath, original, cancellationToken).ConfigureAwait(false);
                messages.Add("失败：sshd 配置校验未通过（未重启 sshd），已恢复原配置：" + test.Output.Trim());
                _settings.Logger.Error("sshd_config 校验失败，已回滚：" + test.Output);
                return (false, messages);
            }

            messages.Add("sshd_config 语法校验通过。");
        }

        var shell = GetDefaultShell();
        if (!string.IsNullOrWhiteSpace(shell)
            && shell.Contains("powershell", StringComparison.OrdinalIgnoreCase))
        {
            messages.Add(
                "警告：sshd DefaultShell 为 PowerShell。建议改为 cmd.exe，否则强制命令的退出码与二进制流需按 M0 清单实测。");
        }

        var restart = await ShellRunner.RunPowerShellAsync(
                "Restart-Service sshd -Force -ErrorAction Stop",
                30000,
                cancellationToken)
            .ConfigureAwait(false);
        if (restart.ExitCode == 0)
        {
            messages.Add("sshd 已重启，现有 SSH 会话会断开。");
            return (true, messages);
        }

        messages.Add("失败：重启 sshd 失败：" + restart.Output);
        return (false, messages);
    }

    /// <summary>替换或追加一个托管块，块不存在时追加到文件末尾。</summary>
    private static string UpsertManagedBlock(string text, string begin, string end, string block)
    {
        var startIndex = text.IndexOf(begin, StringComparison.Ordinal);
        var endIndex = startIndex >= 0
            ? text.IndexOf(end, startIndex + begin.Length, StringComparison.Ordinal)
            : -1;
        if (startIndex >= 0 && endIndex > startIndex)
        {
            var endOfBlock = endIndex + end.Length;
            if (endOfBlock < text.Length && text[endOfBlock] == '\r')
            {
                endOfBlock++;
            }

            if (endOfBlock < text.Length && text[endOfBlock] == '\n')
            {
                endOfBlock++;
            }

            return text[..startIndex] + block + text[endOfBlock..];
        }

        return text.TrimEnd() + "\r\n\r\n" + block;
    }

    /// <summary>删除托管块；不存在时原样返回。</summary>
    private static string RemoveManagedBlock(string text, string begin, string end)
    {
        var startIndex = text.IndexOf(begin, StringComparison.Ordinal);
        if (startIndex < 0)
        {
            return text;
        }

        var endIndex = text.IndexOf(end, startIndex + begin.Length, StringComparison.Ordinal);
        if (endIndex < 0)
        {
            return text;
        }

        var endOfBlock = endIndex + end.Length;
        if (endOfBlock < text.Length && text[endOfBlock] == '\r')
        {
            endOfBlock++;
        }

        if (endOfBlock < text.Length && text[endOfBlock] == '\n')
        {
            endOfBlock++;
        }

        return text[..startIndex] + text[endOfBlock..];
    }

    /// <summary>注释掉首个 Match 之前未注释的全局 Port 行（保留原文，便于追溯与恢复）。</summary>
    private static string DisableGlobalPortDirectives(string text, out int disabledCount)
    {
        disabledCount = 0;
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var inMatch = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0 || trimmed[0] == '#')
            {
                continue;
            }

            var space = trimmed.IndexOfAny(new[] { ' ', '\t' });
            var keyword = space >= 0 ? trimmed[..space] : trimmed;
            if (keyword.Equals("Match", StringComparison.OrdinalIgnoreCase))
            {
                inMatch = true;
                continue;
            }

            if (!inMatch && keyword.Equals("Port", StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = "# Disabled by LanGit: " + trimmed;
                disabledCount++;
            }
        }

        return string.Join("\r\n", lines);
    }

    /// <summary>是否存在未注释的 Include 指令。</summary>
    private static bool HasActiveIncludeDirective(string text)
    {
        foreach (var line in text.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Include ", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("Include\t", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>定位 sshd.exe：优先取 sshd 服务的实际可执行文件路径，兼容自定义安装目录。</summary>
    private static async Task<string?> LocateSshdExecutableAsync(CancellationToken cancellationToken)
    {
        string? fromService = null;
        try
        {
            var result = await ShellRunner.RunPowerShellAsync(
                    "(Get-CimInstance Win32_Service -Filter \"Name='sshd'\" -ErrorAction SilentlyContinue).PathName",
                    15000,
                    cancellationToken)
                .ConfigureAwait(false);
            var raw = result.Output.Trim();
            if (raw.StartsWith('"'))
            {
                var end = raw.IndexOf('"', 1);
                if (end > 1)
                {
                    fromService = raw[1..end];
                }
            }
            else if (raw.Length > 0)
            {
                fromService = raw.Split(' ')[0];
            }
        }
        catch
        {
            // 查询服务路径失败时退回默认安装路径。
        }

        foreach (var candidate in new[]
                 {
                     fromService,
                     Path.Combine(
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         "OpenSSH",
                         "sshd.exe"),
                     Path.Combine(Environment.SystemDirectory, "OpenSSH", "sshd.exe"),
                 })
        {
            if (!string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// 校验 SSH 公钥通道是否真的可用：sshd 托管块里有指向 authorized_keys 的绝对路径，
    /// 且该文件确实存在。只查账户存在远远不够——账户在、公钥写错地方，登录照样失败。
    /// </summary>
    public (bool Ready, string Detail) CheckSshKeyReadiness(string userName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return (true, "非 Windows 平台不校验 authorized_keys 位置。");
        }

        var keysPath = _paths.GetAuthorizedKeysPath(userName);
        var expected = SshHomeResolver.ToSshdPath(keysPath);
        var configPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "ssh",
            "sshd_config");

        string? configured = null;
        try
        {
            if (File.Exists(configPath))
            {
                foreach (var line in File.ReadAllLines(configPath))
                {
                    var trimmed = line.Trim();
                    if (trimmed.StartsWith("AuthorizedKeysFile", StringComparison.OrdinalIgnoreCase))
                    {
                        configured = trimmed["AuthorizedKeysFile".Length..].Trim();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, $"无法读取 sshd_config 校验公钥路径：{ex.Message}");
        }

        if (!string.Equals(configured, expected, StringComparison.OrdinalIgnoreCase))
        {
            return (false,
                $"sshd 未指向 {expected}（当前为 {configured ?? "默认按家目录解析"}），"
                + "公钥可能写在 sshd 不会读取的位置；请以管理员身份运行 Server 后重新应用 SSH 配置。");
        }

        if (!File.Exists(keysPath))
        {
            return (false, $"未找到 {keysPath}，客户端无法通过公钥登录；请重新应用 SSH 配置。");
        }

        return (true, $"公钥文件就绪：{keysPath}。");
    }

    /// <summary>读取 OpenSSH DefaultShell 注册表值。</summary>
    private static string? GetDefaultShell()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\OpenSSH");
            return key?.GetValue("DefaultShell") as string;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>按当前配置重建 API 与 SSH 端口的局域网防火墙规则。</summary>
    public Task EnsureFirewallAsync(CancellationToken cancellationToken = default)
    {
        return ApplyFirewallAsync(cancellationToken);
    }

    /// <summary>为 API 与 SSH 端口重建局域网防火墙规则（幂等，端口变化时同步更新）。</summary>
    private async Task ApplyFirewallAsync(CancellationToken cancellationToken)
    {
        var apiPort = _settings.Config.ApiPort.ToString(CultureInfo.InvariantCulture);
        var sshPort = _settings.Config.SshPort.ToString(CultureInfo.InvariantCulture);
        var script = string.Format(
            CultureInfo.InvariantCulture,
            "$api = Get-NetFirewallRule -DisplayName 'LanGit API' -ErrorAction SilentlyContinue; " +
            "if ($api) {{ $api | Remove-NetFirewallRule }}; " +
            "New-NetFirewallRule -DisplayName 'LanGit API' -Direction Inbound " +
            "-Protocol TCP -LocalPort {0} -RemoteAddress LocalSubnet -Action Allow | Out-Null; " +
            "$ssh = Get-NetFirewallRule -DisplayName 'LanGit SSH' -ErrorAction SilentlyContinue; " +
            "if ($ssh) {{ $ssh | Remove-NetFirewallRule }}; " +
            "New-NetFirewallRule -DisplayName 'LanGit SSH' -Direction Inbound " +
            "-Protocol TCP -LocalPort {1} -RemoteAddress LocalSubnet -Action Allow | Out-Null",
            apiPort,
            sshPort);
        var result = await ShellRunner.RunPowerShellAsync(script, 30000, cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(result.Output);
        }
    }

    /// <summary>
    /// 执行 icacls。失败必须抛出，否则“目录 ACL 已应用”这类日志会成为假成功——
    /// 账户不存在时 icacls 必然失败，静默吞掉会让排障方向完全偏离。
    /// </summary>
    private void RunIcacls(string path, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "icacls.exe",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(path);
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo);
        if (process is null)
        {
            throw new InvalidOperationException("无法启动 icacls.exe。");
        }

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(8000))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // 进程可能已退出。
            }

            throw new InvalidOperationException($"icacls 超时（8 秒），路径：{path}");
        }

        var output = (outputTask.GetAwaiter().GetResult() + errorTask.GetAwaiter().GetResult()).Trim();
        if (process.ExitCode != 0)
        {
            _settings.Logger.Warn($"icacls 失败 {path}：{output}");
            throw new InvalidOperationException(
                $"icacls 失败（退出码 {process.ExitCode}），路径：{path}；输出：{output}");
        }
    }
}
