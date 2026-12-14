using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using LanGit.Shared.Diagnostics;

namespace LanGit.Studio.Services;

/// <summary>Git 进度事件。Percent 为 0-100，Text 为原始进度行摘要。</summary>
public sealed record GitProgress(int Percent, string Text);

/// <summary>Git 命令执行失败，Message 已翻译为面向用户的中文说明。</summary>
public sealed class GitOperationException : Exception
{
    /// <summary>创建异常。</summary>
    public GitOperationException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// 基于 git.exe 的网络操作封装（clone / fetch / pull / push）。
/// 访问本局域网服务端时，客户端托管生成 RSA 密钥，通过 GIT_SSH_COMMAND 指定私钥与 known_hosts；
/// 访问 GitHub 等外部远端时不做任何注入，沿用用户自己的 ssh-agent 与凭据管理器。
/// </summary>
public sealed partial class GitCli
{
    private readonly string? _gitPath;
    private readonly string? _sshPath;
    private readonly string _privateKeyPath;
    private readonly string _knownHostsPath;

    /// <summary>创建 Git 命令行封装。</summary>
    public GitCli(string? configuredGitPath, string privateKeyPath, string knownHostsPath)
    {
        _gitPath = ResolveGit(configuredGitPath);
        _sshPath = ResolveSsh(_gitPath);
        _privateKeyPath = privateKeyPath;
        _knownHostsPath = knownHostsPath;
    }

    /// <summary>是否找到了 git.exe。</summary>
    public bool IsAvailable => !string.IsNullOrWhiteSpace(_gitPath);

    /// <summary>解析 git.exe 路径。</summary>
    public static string? ResolveGit(string? configuredPath)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
        {
            return Path.GetFullPath(configuredPath);
        }

        var pathValue = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "git.exe");
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                 })
        {
            var candidate = Path.Combine(root, "Git", "cmd", "git.exe");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// 查找可用的 ssh.exe。优先使用 Git for Windows 自带的 usr\bin\ssh.exe，
    /// 其次 PATH 与 Windows OpenSSH，避免 GIT_SSH_COMMAND 中的裸 ssh 找不到程序。
    /// </summary>
    public static string? ResolveSsh(string? gitPath)
    {
        if (!string.IsNullOrWhiteSpace(gitPath))
        {
            var gitDirectory = Path.GetDirectoryName(gitPath);
            if (!string.IsNullOrWhiteSpace(gitDirectory))
            {
                var candidates = new[]
                {
                    Path.Combine(gitDirectory, "..", "usr", "bin", "ssh.exe"),
                    Path.Combine(gitDirectory, "usr", "bin", "ssh.exe"),
                    Path.Combine(gitDirectory, "..", "bin", "ssh.exe"),
                };
                foreach (var candidate in candidates)
                {
                    var full = Path.GetFullPath(candidate);
                    if (File.Exists(full))
                    {
                        return full;
                    }
                }
            }
        }

        var pathValue = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), "ssh.exe");
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        var windowsSsh = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32",
            "OpenSSH",
            "ssh.exe");
        return File.Exists(windowsSsh) ? windowsSsh : null;
    }

    /// <summary>克隆仓库到目标目录。</summary>
    public async Task CloneAsync(
        string url,
        string targetPath,
        IProgress<GitProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        var parent = Path.GetDirectoryName(targetPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        if (Directory.Exists(targetPath) && Directory.EnumerateFileSystemEntries(targetPath).Any())
        {
            throw new GitOperationException("目标目录已存在且不为空。");
        }

        await RunAsync(
                new[] { "clone", "--progress", "--", url, targetPath },
                workingDirectory: null,
                useLanGitIdentity: true,
                progress,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// 从指定远端拉取并合并当前分支。
    /// 优先使用本地上游配置：本地分支名与远端分支名不一致时（本地 dev 跟踪 origin/develop），
    /// 强行按同名分支拉取会报“找不到远端引用”。只有在分支没有上游时才退回显式
    /// remote/branch —— 那正是刚发布上来、还没设置上游的场景。
    /// </summary>
    public Task PullAsync(
        string repositoryPath,
        string branch,
        string remoteName,
        bool useLanGitIdentity,
        IProgress<GitProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        var arguments = HasUpstream(repositoryPath)
            ? new[] { "pull", "--no-rebase", "--progress" }
            : new[] { "pull", "--no-rebase", "--progress", remoteName, branch };
        return RunAsync(
            arguments,
            repositoryPath,
            useLanGitIdentity,
            progress,
            cancellationToken);
    }

    /// <summary>
    /// 当前分支是否配置了上游。只读本地配置，不做任何网络访问。
    /// </summary>
    private static bool HasUpstream(string repositoryPath)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(GitLocal.GetUpstreamRemoteName(repositoryPath));
        }
        catch
        {
            // 读取失败时按“没有上游”处理：显式指定 remote/branch 至少能把刚发布的仓库拉下来。
            return false;
        }
    }

    /// <summary>推送当前分支并设置上游。</summary>
    public Task PushAsync(
        string repositoryPath,
        string branch,
        string remoteName,
        bool useLanGitIdentity,
        IProgress<GitProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(
            new[] { "push", "--progress", "-u", remoteName, branch },
            repositoryPath,
            useLanGitIdentity,
            progress,
            cancellationToken);
    }

    /// <summary>推送全部本地分支（不含标签），用于把已有仓库整体发布到服务器。</summary>
    public Task PushAllBranchesAsync(
        string repositoryPath,
        string remoteName,
        bool useLanGitIdentity,
        IProgress<GitProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(
            new[] { "push", "--progress", "--all", remoteName },
            repositoryPath,
            useLanGitIdentity,
            progress,
            cancellationToken);
    }

    /// <summary>静默抓取远程引用，用于刷新领先/落后统计。</summary>
    public Task FetchAsync(
        string repositoryPath,
        string remoteName,
        bool useLanGitIdentity,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(
            new[] { "fetch", "--prune", "--quiet", remoteName },
            repositoryPath,
            useLanGitIdentity,
            progress: null,
            cancellationToken);
    }

    /// <summary>把 Git 原始错误翻译成用户可执行的中文提示。</summary>
    public static string Translate(string raw)
    {
        var text = raw.Trim();
        if (text.Length == 0)
        {
            return "Git 操作失败。";
        }

        if (text.Contains("LanGit: 推送被拒绝", StringComparison.Ordinal)
            || text.Contains("remote: LanGit:", StringComparison.Ordinal))
        {
            return text;
        }

        if (text.Contains("Permission denied (publickey", StringComparison.OrdinalIgnoreCase)
            || text.Contains("publickey", StringComparison.OrdinalIgnoreCase))
        {
            // 服务端“公钥没生效”与“账号被停用”在客户端看起来完全一样，
            // 提示里要同时给出两条可执行路径，避免用户只盯着自己的账号权限。
            return "SSH 公钥认证失败：请确认公钥已在服务端启用、账号未停用；"
                   + "若都正常，请让管理员在服务器“设置”页点“应用 SSH 配置”重建公钥文件。";
        }

        if (text.Contains("Host key verification failed", StringComparison.OrdinalIgnoreCase))
        {
            return "主机指纹校验失败：远程主机可能与 known_hosts 记录不一致。";
        }

        if (text.Contains("non-fast-forward", StringComparison.OrdinalIgnoreCase)
            || text.Contains("fetch first", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Updates were rejected because the tip", StringComparison.OrdinalIgnoreCase))
        {
            return "远程分支有新的提交，当前推送不是快进更新。请先拉取并合并后再推送。";
        }

        if (text.Contains("no tracking information", StringComparison.OrdinalIgnoreCase))
        {
            return "当前分支没有上游分支，请先执行一次推送以设置上游。";
        }

        if (text.Contains("hooks", StringComparison.OrdinalIgnoreCase)
            || text.Contains("保护组件缺失", StringComparison.Ordinal))
        {
            return "仓库保护组件缺失，请联系管理员修复。";
        }

        if (text.Contains("Connection refused", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Connection timed out", StringComparison.OrdinalIgnoreCase)
            || text.Contains("No route to host", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Could not resolve host", StringComparison.OrdinalIgnoreCase))
        {
            return "无法连接服务器：请检查地址、端口、防火墙与 SSH 服务状态。";
        }

        if (text.Contains("Could not read from remote repository", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Repository not found", StringComparison.OrdinalIgnoreCase))
        {
            return "无法访问远程仓库：请检查仓库名、成员权限与服务器状态。";
        }

        return text.Length > 4000 ? text[..4000] : text;
    }

    /// <summary>
    /// 执行 Git 并读取输出；失败时抛出已翻译的异常。
    /// useLanGitIdentity 为 true 时注入客户端托管的私钥与 known_hosts 并禁止交互；
    /// 访问 GitHub 等外部远端时为 false，交给用户自己的 ssh-agent 与凭据管理器。
    /// </summary>
    private async Task<string> RunAsync(
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        bool useLanGitIdentity,
        IProgress<GitProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!IsAvailable)
        {
            throw new GitOperationException(
                "未找到 git.exe。请安装 Git for Windows，或在设置中指定 git.exe 路径。");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = _gitPath!,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        if (useLanGitIdentity)
        {
            // 只对局域网服务端禁用交互式凭据，避免外部远端的凭据管理器被误禁。
            startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
            startInfo.Environment["GCM_INTERACTIVE"] = "never";
        }

        if (useLanGitIdentity && File.Exists(_privateKeyPath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_knownHostsPath)!);
            if (!File.Exists(_knownHostsPath))
            {
                File.WriteAllText(_knownHostsPath, string.Empty);
            }

            var key = _privateKeyPath.Replace('\\', '/');
            var knownHosts = _knownHostsPath.Replace('\\', '/');
            var sshCommand = string.IsNullOrWhiteSpace(_sshPath)
                ? "ssh"
                : "\"" + _sshPath.Replace('\\', '/') + "\"";
            startInfo.Environment["GIT_SSH_COMMAND"] =
                $"{sshCommand} -i \"{key}\" -o IdentitiesOnly=yes -o BatchMode=yes "
                + $"-o StrictHostKeyChecking=accept-new -o UserKnownHostsFile=\"{knownHosts}\"";
            startInfo.Environment["GIT_SSH_VARIANT"] = "ssh";
        }

        var output = new StringBuilder();
        // 只记录子命令与目标目录；不含凭据（私钥路径由环境变量注入，不写入日志）。
        AppLog.Info("执行 git " + string.Join(' ', arguments) + "（目录：" + (workingDirectory ?? "默认") + "）");
        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            AppLog.Error("启动 git.exe 失败。", ex);
            throw new GitOperationException("启动 git.exe 失败：" + ex.Message);
        }

        process.StandardInput.Close();
        var stdoutTask = PumpAsync(process.StandardOutput, output, progress, cancellationToken);
        var stderrTask = PumpAsync(process.StandardError, output, progress, cancellationToken);
        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // 进程可能已经退出。
            }

            AppLog.Warn("git 操作已取消：" + string.Join(' ', arguments));
            throw;
        }

        await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        if (process.ExitCode != 0)
        {
            AppLog.Error(
                "git 失败（退出码 " + process.ExitCode + "）："
                + string.Join(' ', arguments) + Environment.NewLine + output);
            throw new GitOperationException(Translate(output.ToString()));
        }

        AppLog.Info("git 成功：" + string.Join(' ', arguments));
        return output.ToString();
    }

    /// <summary>逐行读取输出并上报百分比进度。</summary>
    private static async Task PumpAsync(
        StreamReader reader,
        StringBuilder output,
        IProgress<GitProgress>? progress,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            output.AppendLine(line);
            if (progress is null || string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            var match = PercentRegex().Match(line);
            if (match.Success && int.TryParse(match.Groups[1].Value, out var percent))
            {
                progress.Report(new GitProgress(Math.Clamp(percent, 0, 100), line.Trim()));
            }
            else if (line.StartsWith("remote:", StringComparison.OrdinalIgnoreCase)
                     || line.StartsWith("Cloning into", StringComparison.OrdinalIgnoreCase)
                     || line.Contains("Writing objects", StringComparison.OrdinalIgnoreCase)
                     || line.Contains("Resolving deltas", StringComparison.OrdinalIgnoreCase))
            {
                progress.Report(new GitProgress(0, line.Trim()));
            }
        }
    }

    [GeneratedRegex(@"(\d{1,3})%", RegexOptions.CultureInvariant)]
    private static partial Regex PercentRegex();
}
