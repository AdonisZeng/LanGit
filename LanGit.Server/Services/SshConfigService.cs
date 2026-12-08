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
        try
        {
            var created = await EnsureLocalUserAsync(user, cancellationToken).ConfigureAwait(false);
            Info(created ? $"已创建本地账户 {user}。" : $"本地账户 {user} 已存在。");
        }
        catch (Exception ex)
        {
            Fail("创建 SSH 账户失败：" + ex.Message);
        }

        try
        {
            EnsureUserProfile(user);
            Info("SSH 账户目录已就绪。");
        }
        catch (Exception ex)
        {
            Fail("创建 SSH 账户目录失败：" + ex.Message);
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

        try
        {
            WriteGitConfig(user);
            Info("lanssh 的 .gitconfig 已写入 safe.directory。");
        }
        catch (Exception ex)
        {
            Fail("写入 .gitconfig 失败：" + ex.Message);
        }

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

    /// <summary>创建本地非管理员账户；已存在则返回 false。</summary>
    private async Task<bool> EnsureLocalUserAsync(string userName, CancellationToken cancellationToken)
    {
        var check = await ShellRunner.RunAsync(
                "net.exe",
                new[] { "user", userName },
                10000,
                cancellationToken)
            .ConfigureAwait(false);
        if (check.ExitCode == 0)
        {
            return false;
        }

        var password = PasswordHasher.GenerateTemporaryPassword(24) + "aA1!";
        var result = await ShellRunner.RunAsync(
                "net.exe",
                new[]
                {
                    "user", userName, password, "/add",
                    "/fullname:LanGit SSH", "/comment:LanGit SSH account",
                    "/passwordchg:no", "/expires:never",
                },
                15000,
                cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(result.Output);
        }

        return true;
    }

    /// <summary>创建 lanssh 的用户目录、.ssh 与可写的 Temp。</summary>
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
        var block =
            "# BEGIN LanGit\r\n" +
            $"Match User {userName}\r\n" +
            "    PubkeyAuthentication yes\r\n" +
            "    PasswordAuthentication no\r\n" +
            "    AllowTcpForwarding no\r\n" +
            "    AllowAgentForwarding no\r\n" +
            "    PermitTTY no\r\n" +
            "    X11Forwarding no\r\n" +
            "# END LanGit\r\n";

        const string begin = "# BEGIN LanGit";
        const string end = "# END LanGit";
        var startIndex = original.IndexOf(begin, StringComparison.Ordinal);
        var endIndex = original.IndexOf(end, StringComparison.Ordinal);
        string updated;
        if (startIndex >= 0 && endIndex > startIndex)
        {
            var endOfBlock = endIndex + end.Length;
            if (endOfBlock < original.Length && original[endOfBlock] == '\r')
            {
                endOfBlock += 2;
            }
            else if (endOfBlock < original.Length && original[endOfBlock] == '\n')
            {
                endOfBlock += 1;
            }

            updated = original[..startIndex] + block + original[endOfBlock..];
        }
        else
        {
            updated = original.TrimEnd() + "\r\n\r\n" + block;
        }

        var backup = configPath + ".lanGitBackup";
        if (!File.Exists(backup))
        {
            await File.WriteAllTextAsync(backup, original, cancellationToken).ConfigureAwait(false);
        }

        var temp = configPath + ".tmp";
        await File.WriteAllTextAsync(temp, updated, cancellationToken).ConfigureAwait(false);
        File.Move(temp, configPath, overwrite: true);
        messages.Add("sshd_config 托管块已更新，原文件备份为 sshd_config.lanGitBackup。");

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

    /// <summary>为 API 与 SSH 端口添加局域网防火墙规则（幂等）。</summary>
    private async Task ApplyFirewallAsync(CancellationToken cancellationToken)
    {
        var apiPort = _settings.Config.ApiPort.ToString(CultureInfo.InvariantCulture);
        var sshPort = _settings.Config.SshPort.ToString(CultureInfo.InvariantCulture);
        var script = string.Format(
            CultureInfo.InvariantCulture,
            "$api = Get-NetFirewallRule -DisplayName 'LanGit API' -ErrorAction SilentlyContinue; " +
            "if (-not $api) {{ New-NetFirewallRule -DisplayName 'LanGit API' -Direction Inbound " +
            "-Protocol TCP -LocalPort {0} -RemoteAddress LocalSubnet -Action Allow | Out-Null }}; " +
            "$ssh = Get-NetFirewallRule -DisplayName 'LanGit SSH' -ErrorAction SilentlyContinue; " +
            "if (-not $ssh) {{ New-NetFirewallRule -DisplayName 'LanGit SSH' -Direction Inbound " +
            "-Protocol TCP -LocalPort {1} -RemoteAddress LocalSubnet -Action Allow | Out-Null }}",
            apiPort,
            sshPort);
        var result = await ShellRunner.RunPowerShellAsync(script, 30000, cancellationToken)
            .ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException(result.Output);
        }
    }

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
        process?.WaitForExit(8000);
        if (process is not null && process.ExitCode != 0)
        {
            var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
            _settings.Logger.Warn($"icacls 失败 {path}：{output.Trim()}");
        }
    }
}
