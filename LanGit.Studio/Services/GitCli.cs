using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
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

/// <summary>服务器主机密钥及 SHA256 指纹。</summary>
public sealed record HostKeyEntry(string KeyType, string Fingerprint, string KeyLine);

/// <summary>首次连接时需要用户确认的主机指纹信息。</summary>
public sealed record HostKeyInfo(string Host, int Port, IReadOnlyList<HostKeyEntry> Keys);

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
    private readonly Func<HostKeyInfo, bool>? _hostKeyApprover;
    private readonly SemaphoreSlim _hostKeyGate = new(1, 1);

    /// <summary>创建 Git 命令行封装。</summary>
    public GitCli(
        string? configuredGitPath,
        string privateKeyPath,
        string knownHostsPath,
        Func<HostKeyInfo, bool>? hostKeyApprover = null)
    {
        _gitPath = ResolveGit(configuredGitPath);
        _sshPath = ResolveSsh(_gitPath);
        _privateKeyPath = privateKeyPath;
        _knownHostsPath = knownHostsPath;
        _hostKeyApprover = hostKeyApprover;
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

        // 客户端安装包自带 MinGit，优先使用内置 git.exe，保证目标机无需预装 Git。
        foreach (var relative in new[]
                 {
                     Path.Combine("mingit", "cmd", "git.exe"),
                     Path.Combine("mingit", "ucrt64", "bin", "git.exe"),
                 })
        {
            var bundled = Path.Combine(AppContext.BaseDirectory, relative);
            if (File.Exists(bundled))
            {
                return Path.GetFullPath(bundled);
            }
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

        await EnsureHostTrustedAsync(url, cancellationToken).ConfigureAwait(false);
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
    public async Task PullAsync(
        string repositoryPath,
        string branch,
        string remoteName,
        bool useLanGitIdentity,
        IProgress<GitProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        await EnsureRemoteHostTrustedAsync(repositoryPath, remoteName, useLanGitIdentity, cancellationToken)
            .ConfigureAwait(false);
        var arguments = HasUpstream(repositoryPath)
            ? new[] { "pull", "--no-rebase", "--progress" }
            : new[] { "pull", "--no-rebase", "--progress", remoteName, branch };
        await RunAsync(
                arguments,
                repositoryPath,
                useLanGitIdentity,
                progress,
                cancellationToken)
            .ConfigureAwait(false);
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
    public async Task PushAsync(
        string repositoryPath,
        string branch,
        string remoteName,
        bool useLanGitIdentity,
        IProgress<GitProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        await EnsureRemoteHostTrustedAsync(repositoryPath, remoteName, useLanGitIdentity, cancellationToken)
            .ConfigureAwait(false);
        await RunAsync(
                new[] { "push", "--progress", "-u", remoteName, branch },
                repositoryPath,
                useLanGitIdentity,
                progress,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>推送全部本地分支（不含标签），用于把已有仓库整体发布到服务器。</summary>
    public async Task PushAllBranchesAsync(
        string repositoryPath,
        string remoteName,
        bool useLanGitIdentity,
        IProgress<GitProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        await EnsureRemoteHostTrustedAsync(repositoryPath, remoteName, useLanGitIdentity, cancellationToken)
            .ConfigureAwait(false);
        await RunAsync(
                new[] { "push", "--progress", "--all", remoteName },
                repositoryPath,
                useLanGitIdentity,
                progress,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>静默抓取远程引用，用于刷新领先/落后统计。</summary>
    public async Task FetchAsync(
        string repositoryPath,
        string remoteName,
        bool useLanGitIdentity,
        CancellationToken cancellationToken = default)
    {
        await EnsureRemoteHostTrustedAsync(repositoryPath, remoteName, useLanGitIdentity, cancellationToken)
            .ConfigureAwait(false);
        await RunAsync(
                new[] { "fetch", "--prune", "--quiet", remoteName },
                repositoryPath,
                useLanGitIdentity,
                progress: null,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>从本地远端配置取 URL，并在使用局域网身份时校验主机指纹。</summary>
    private async Task EnsureRemoteHostTrustedAsync(
        string repositoryPath,
        string remoteName,
        bool useLanGitIdentity,
        CancellationToken cancellationToken)
    {
        if (!useLanGitIdentity)
        {
            return;
        }

        var url = GitLocal.GetRemoteUrl(repositoryPath, remoteName);
        if (!string.IsNullOrWhiteSpace(url))
        {
            await EnsureHostTrustedAsync(url, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 首次连接某个 SSH 主机时，先用临时 known_hosts 获取主机密钥，
    /// 让用户核对 SHA256 指纹并确认后再写入正式 known_hosts。
    /// 已有记录或指纹不匹配时不做跳过，直接交给 ssh 按严格模式校验。
    /// </summary>
    private async Task EnsureHostTrustedAsync(string url, CancellationToken cancellationToken)
    {
        if (!TryParseSshTarget(url, out var host, out var port, out var user))
        {
            return;
        }

        if (HasKnownHost(host, port))
        {
            return;
        }

        await _hostKeyGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (HasKnownHost(host, port))
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(_sshPath))
            {
                throw new GitOperationException("未找到 ssh.exe，无法校验服务器主机指纹。");
            }

            var keys = await ScanHostKeysAsync(host, port, user, cancellationToken).ConfigureAwait(false);
            if (keys.Count == 0)
            {
                throw new GitOperationException("无法读取服务器主机指纹，请检查服务器地址、SSH 端口与防火墙。");
            }

            var info = new HostKeyInfo(host, port, keys);
            if (_hostKeyApprover is null || !_hostKeyApprover(info))
            {
                throw new GitOperationException("已取消：未信任服务器主机指纹。");
            }

            AppendKnownHosts(keys);
        }
        finally
        {
            _hostKeyGate.Release();
        }
    }

    /// <summary>解析 ssh:// 或 scp 形式（[user@]host:path）的 SSH 地址；非 SSH 地址返回 false。</summary>
    private static bool TryParseSshTarget(string url, out string host, out int port, out string user)
    {
        host = string.Empty;
        user = string.Empty;
        port = 22;
        var text = (url ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return false;
        }

        // scp 形式（user@host:path 或 host:path）：不带端口，按默认 22 处理。
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            var scp = ScpTargetRegex().Match(text);
            if (!scp.Success)
            {
                return false;
            }

            host = scp.Groups["host"].Value.Trim('[', ']');
            user = scp.Groups["user"].Success ? scp.Groups["user"].Value : string.Empty;
            return host.Length > 0;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, "ssh", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        host = uri.Host.Trim('[', ']');
        if (host.Length == 0)
        {
            return false;
        }

        if (!uri.IsDefaultPort)
        {
            port = uri.Port;
        }

        user = Uri.UnescapeDataString(uri.UserInfo.Split(':', 2)[0]);
        return true;
    }

    /// <summary>判断 known_hosts 是否已有该主机端口的记录（兼容 HashKnownHosts）。</summary>
    private bool HasKnownHost(string host, int port)
    {
        try
        {
            if (!File.Exists(_knownHostsPath))
            {
                return false;
            }

            var target = port == 22 ? host : $"[{host}]:{port}";
            foreach (var line in File.ReadLines(_knownHostsPath))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed[0] == '#')
                {
                    continue;
                }

                var hostField = trimmed.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries)[0];
                foreach (var item in hostField.Split(','))
                {
                    if (string.Equals(item, target, StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    if (item.StartsWith("|1|", StringComparison.Ordinal) && HashedHostMatches(item, target))
                    {
                        return true;
                    }
                }
            }
        }
        catch
        {
            // 文件不可读时按“没有记录”处理，后续 ssh 严格校验仍会失败而不是放行。
        }

        return false;
    }

    /// <summary>按 OpenSSH HashKnownHosts 的 HMAC-SHA1 规则校验哈希主机名。</summary>
    private static bool HashedHostMatches(string entry, string host)
    {
        try
        {
            var parts = entry.Split('|');
            if (parts.Length != 4 || parts[0].Length != 0 || parts[1] != "1")
            {
                return false;
            }

            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            using var hmac = new HMACSHA1(salt);
            var actual = hmac.ComputeHash(Encoding.UTF8.GetBytes(host));
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>用临时 known_hosts 完成握手并读取服务器主机密钥（认证必然失败，不关心退出码）。</summary>
    private async Task<IReadOnlyList<HostKeyEntry>> ScanHostKeysAsync(
        string host,
        int port,
        string user,
        CancellationToken cancellationToken)
    {
        var temp = Path.Combine(
            Path.GetTempPath(),
            "LanGit-known-hosts-" + Guid.NewGuid().ToString("N"));
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = _sshPath!,
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            var arguments = new[]
            {
                "-p", port.ToString(CultureInfo.InvariantCulture),
                "-o", "BatchMode=yes",
                "-o", "ConnectTimeout=10",
                "-o", "StrictHostKeyChecking=accept-new",
                "-o", "UserKnownHostsFile=" + temp,
                "-o", "GlobalKnownHostsFile=NUL",
                "-o", "PubkeyAuthentication=no",
                "-o", "PasswordAuthentication=no",
                "-o", "KbdInteractiveAuthentication=no",
                "-o", "PreferredAuthentications=none",
                "-o", "GSSAPIAuthentication=no",
                "-o", "LogLevel=ERROR",
            };
            foreach (var argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            if (!string.IsNullOrWhiteSpace(user))
            {
                startInfo.ArgumentList.Add("-l");
                startInfo.ArgumentList.Add(user);
            }

            startInfo.ArgumentList.Add(host);
            startInfo.ArgumentList.Add("exit");

            using var process = Process.Start(startInfo)
                                ?? throw new GitOperationException("无法启动 ssh.exe 读取服务器主机指纹。");
            var errorTask = process.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // 进程可能已退出。
                }

                throw new GitOperationException("读取服务器主机指纹超时。");
            }

            var errorText = await errorTask.ConfigureAwait(false);
            if (!File.Exists(temp))
            {
                throw new GitOperationException(
                    "无法读取服务器主机指纹："
                    + (string.IsNullOrWhiteSpace(errorText) ? "SSH 未返回主机密钥。" : errorText.Trim()));
            }

            var entries = new List<HostKeyEntry>();
            foreach (var line in await File.ReadAllLinesAsync(temp, cancellationToken).ConfigureAwait(false))
            {
                var trimmed = line.Trim();
                if (trimmed.Length == 0 || trimmed[0] == '#')
                {
                    continue;
                }

                var parts = trimmed.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3)
                {
                    continue;
                }

                byte[] blob;
                try
                {
                    blob = Convert.FromBase64String(parts[2]);
                }
                catch (FormatException)
                {
                    continue;
                }

                var fingerprint = "SHA256:"
                                  + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');
                entries.Add(new HostKeyEntry(parts[1], fingerprint, trimmed));
            }

            return entries;
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch
            {
                // 临时文件清理失败不影响连接。
            }
        }
    }

    /// <summary>用户确认后把主机密钥追加到客户端托管的 known_hosts。</summary>
    private void AppendKnownHosts(IReadOnlyList<HostKeyEntry> keys)
    {
        var directory = Path.GetDirectoryName(_knownHostsPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var existing = File.Exists(_knownHostsPath) ? File.ReadAllText(_knownHostsPath) : string.Empty;
        var builder = new StringBuilder(existing);
        if (builder.Length > 0 && builder[^1] != '\n')
        {
            builder.Append('\n');
        }

        foreach (var key in keys)
        {
            if (builder.ToString().Contains(key.KeyLine, StringComparison.Ordinal))
            {
                continue;
            }

            builder.Append(key.KeyLine).Append('\n');
        }

        File.WriteAllText(_knownHostsPath, builder.ToString());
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
            return "主机指纹校验失败：服务器主机密钥与本地 known_hosts 记录不一致。"
                   + "请先核实服务器身份；确认服务器重装或换机后，可在“设置 → 清除已信任主机指纹”后重新连接。";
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
                "未找到 git.exe。请重新安装客户端（安装包内置 MinGit），或在设置中指定 git.exe 路径。");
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
                + $"-o StrictHostKeyChecking=yes -o GlobalKnownHostsFile=NUL "
                + $"-o UserKnownHostsFile=\"{knownHosts}\"";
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

    [GeneratedRegex(
        @"^(?:(?<user>[^@/\s]+)@)?(?<host>\[[0-9a-fA-F:]+\]|[^:/\s]+):(?<path>.+)$",
        RegexOptions.CultureInvariant)]
    private static partial Regex ScpTargetRegex();
}
