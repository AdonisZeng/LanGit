using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using LanGit.Agent.Infrastructure;
using LanGit.Core.Constants;
using LanGit.Core.Data;
using LanGit.Core.Paths;
using LanGit.Core.Security;

namespace LanGit.Agent.Shell;

/// <summary>
/// SSH 强制命令处理入口。完成公钥到用户的映射、仓库与权限校验，
/// 注入可信环境后把标准流原样交给 git upload-pack / receive-pack。
/// </summary>
internal sealed partial class SshShellHandler
{
    /// <summary>执行一次 SSH 会话，返回 Git 子进程退出码或拒绝码。</summary>
    public async Task<int> RunAsync(int keyId)
    {
        // 先加载服务端生成的配置，再清理客户端可能注入的身份变量。
        var paths = new LanPaths();
        AgentConfig config;
        try
        {
            config = AgentConfig.Load(paths);
        }
        catch (Exception ex)
        {
            AgentLog.Error("读取 agent.json 失败：" + ex.Message);
            AgentHost.WriteError("服务器 Agent 配置缺失，请联系管理员。");
            return 1;
        }

        AgentLog.Initialize(config.LogDirectory);
        CleanInheritedEnvironment();

        var originalCommand = Environment.GetEnvironmentVariable(LanEnv.OriginalCommand);
        if (string.IsNullOrWhiteSpace(originalCommand))
        {
            AgentLog.Warn($"公钥 {keyId} 发起了无命令会话，已拒绝。");
            AgentHost.WriteError("仅允许 Git 传输命令。");
            return 1;
        }

        if (!TryParseGitCommand(originalCommand, out var operation, out var pathArgument, out var parseError))
        {
            AgentLog.Warn($"公钥 {keyId} 的命令非法：{originalCommand}");
            AgentHost.WriteError(parseError!);
            return 1;
        }

        if (!RepoName.TryNormalize(pathArgument, out var repoName, out var nameError))
        {
            AgentLog.Warn($"公钥 {keyId} 提交了非法仓库名：{pathArgument}");
            AgentHost.WriteError(nameError!);
            return 1;
        }

        var db = new LanDatabase(config.DbPath);
        KeyWithUserRow? identity;
        RepositoryRow? repository;
        string? access;
        try
        {
            identity = await db.FindKeyWithUserAsync(keyId).ConfigureAwait(false);
            if (identity is null || !identity.KeyActive || identity.RevokedAt is not null)
            {
                AgentLog.Warn($"公钥 {keyId} 不存在或已停用。");
                AgentHost.WriteError("公钥无效或已被吊销，请联系管理员。");
                return 1;
            }

            if (!identity.UserEnabled)
            {
                AgentLog.Warn($"用户 {identity.UserName} 已停用，拒绝 SSH 会话。");
                AgentHost.WriteError("账号已停用，请联系管理员。");
                return 1;
            }

            repository = await db.FindRepositoryByNameAsync(repoName).ConfigureAwait(false);
            if (repository is null)
            {
                AgentHost.WriteError($"仓库 {repoName} 不存在。");
                return 1;
            }

            // 仓库存储位置可迁移，旧位置与新位置可能同时存在仓库，必须按根目录集合校验。
            if (!RepoName.IsUnderAnyRoot(config.GetRepoRoots(), repository.DiskPath))
            {
                AgentLog.Error($"仓库 {repoName} 的 DiskPath 越界：{repository.DiskPath}");
                AgentHost.WriteError("仓库配置异常，请联系管理员。");
                return 1;
            }

            if (!IsStateAllowed(repository.State, operation))
            {
                AgentLog.Warn($"仓库 {repository.Name} 状态为 {repository.State}，拒绝 {operation}。");
                AgentHost.WriteError(repository.State == nameof(Shared.RepositoryState.Deleting)
                    ? "仓库正在删除，暂不可访问。"
                    : "仓库维护中，暂时只允许拉取。");
                return 1;
            }

            access = await db.FindMemberAccessAsync(repository.Id, identity.UserId).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // 数据库不可用时必须 fail-closed，否则权限校验会被绕过。
            AgentLog.Error("ssh-shell 查询数据库失败：" + ex);
            AgentHost.WriteError("服务器数据库不可用，请联系管理员。");
            return 1;
        }

        var permitted = operation == "upload-pack"
            ? PermissionRules.CanRead(identity.Role, access)
            : PermissionRules.CanWrite(identity.Role, access);
        if (!permitted)
        {
            AgentLog.Warn($"用户 {identity.UserName} 对仓库 {repository.Name} 无 {operation} 权限。");
            AgentHost.WriteError(operation == "upload-pack"
                ? $"你没有仓库 {repository.Name} 的读权限。"
                : $"你没有仓库 {repository.Name} 的写权限。");
            return 1;
        }

        if (operation == "receive-pack" && !HookFilesExist(config, repository.Id))
        {
            // hooks 缺失意味着保护与审计都不存在，必须在启动 receive-pack 前拒绝。
            AgentLog.Error($"仓库 {repository.Name} 的 hooks 缺失。");
            AgentHost.WriteError("仓库保护组件缺失，请联系管理员修复。");
            return 1;
        }

        FileStream? sessionLock;
        try
        {
            sessionLock = AcquireSessionLock(config.LocksRoot, repository.Id);
        }
        catch (Exception ex)
        {
            AgentLog.Warn($"仓库 {repository.Name} 会话锁获取失败：{ex.Message}");
            AgentHost.WriteError("仓库正在维护或删除，请稍后重试。");
            return 1;
        }

        using (sessionLock)
        {
            await db.TryTouchKeyAsync(keyId).ConfigureAwait(false);
            InjectTrustedEnvironment(config, identity, repository, operation);
            AgentLog.Info(
                $"用户 {identity.UserName} 以公钥 {keyId} 开始 {operation} 仓库 {repository.Name}。");
            return await StartGitAsync(config, repository, operation).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 清理客户端可能注入的身份与配置变量。
    /// 由于 sshd 未配置 AcceptEnv，正常情况下这些变量不会出现；
    /// 此处仍显式清理，防止误配置或本机调试时被继承。
    /// </summary>
    private static void CleanInheritedEnvironment()
    {
        var toRemove = new List<string>();
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var key = entry.Key as string;
            if (key is null)
            {
                continue;
            }

            if (key.StartsWith("LAN_GIT_", StringComparison.OrdinalIgnoreCase)
                || key.StartsWith("GIT_CONFIG_", StringComparison.OrdinalIgnoreCase)
                || key.Equals("GIT_CONFIG_PARAMETERS", StringComparison.OrdinalIgnoreCase))
            {
                toRemove.Add(key);
            }
        }

        foreach (var key in toRemove)
        {
            Environment.SetEnvironmentVariable(key, null);
        }
    }

    /// <summary>
    /// 解析 SSH_ORIGINAL_COMMAND，只接受单一 Git 服务与单一仓库路径。
    /// </summary>
    private static bool TryParseGitCommand(
        string command,
        out string operation,
        out string path,
        out string? error)
    {
        operation = string.Empty;
        path = string.Empty;
        error = null;

        var match = CommandRegex().Match(command.Trim());
        if (!match.Success)
        {
            error = "仅支持 git-upload-pack 与 git-receive-pack。";
            return false;
        }

        operation = match.Groups["op"].Value.Equals("upload-pack", StringComparison.OrdinalIgnoreCase)
            ? "upload-pack"
            : "receive-pack";

        var rawPath = match.Groups["path"].Value.Trim();
        if (rawPath.Length >= 2
            && ((rawPath[0] == '\'' && rawPath[^1] == '\'')
                || (rawPath[0] == '"' && rawPath[^1] == '"')))
        {
            rawPath = rawPath[1..^1];
        }

        if (rawPath.Length == 0 || rawPath.Contains(' ') || rawPath.Contains('\t'))
        {
            error = "仓库路径参数不合法。";
            return false;
        }

        path = rawPath;
        return true;
    }

    /// <summary>按仓库状判定该传输方向是否允许。</summary>
    private static bool IsStateAllowed(string state, string operation)
    {
        if (string.Equals(state, nameof(Shared.RepositoryState.Deleting), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(state, nameof(Shared.RepositoryState.Maintaining), StringComparison.OrdinalIgnoreCase))
        {
            return operation == "upload-pack";
        }

        return string.Equals(state, nameof(Shared.RepositoryState.Active), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>校验外置 hooks 是否存在且非空。</summary>
    private static bool HookFilesExist(AgentConfig config, int repositoryId)
    {
        var repoHookDir = Path.Combine(config.HooksRoot, repositoryId.ToString(CultureInfo.InvariantCulture));
        return File.Exists(Path.Combine(repoHookDir, "pre-receive"))
               && File.Exists(Path.Combine(repoHookDir, "post-receive"));
    }

    /// <summary>
    /// 以共享读取方式持有仓库会话锁。维护/删除会以独占方式打开同一文件，
    /// 因此本方法失败即表示仓库正在维护或删除。
    /// </summary>
    private static FileStream AcquireSessionLock(string locksRoot, int repositoryId)
    {
        Directory.CreateDirectory(locksRoot);
        var lockPath = Path.Combine(
            locksRoot,
            repositoryId.ToString(CultureInfo.InvariantCulture) + ".lock");
        if (!File.Exists(lockPath))
        {
            File.WriteAllBytes(lockPath, Array.Empty<byte>());
        }

        // FileAccess.Read + FileShare.ReadWrite：多个推送可并行，独占维护会立即失败。
        return new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
    }

    /// <summary>注入服务端计算的可信身份环境变量与 hooks 路径覆盖。</summary>
    private static void InjectTrustedEnvironment(
        AgentConfig config,
        KeyWithUserRow identity,
        RepositoryRow repository,
        string operation)
    {
        Environment.SetEnvironmentVariable(LanEnv.UserId, identity.UserId.ToString(CultureInfo.InvariantCulture));
        Environment.SetEnvironmentVariable(LanEnv.UserName, identity.UserName);
        Environment.SetEnvironmentVariable(LanEnv.Role, identity.Role);
        Environment.SetEnvironmentVariable(LanEnv.RepoId, repository.Id.ToString(CultureInfo.InvariantCulture));
        Environment.SetEnvironmentVariable(LanEnv.RepoName, repository.Name);
        Environment.SetEnvironmentVariable(LanEnv.KeyId, identity.KeyId.ToString(CultureInfo.InvariantCulture));
        Environment.SetEnvironmentVariable(LanEnv.Operation, operation);

        var sshClient = Environment.GetEnvironmentVariable(LanEnv.SshClient);
        if (!string.IsNullOrWhiteSpace(sshClient))
        {
            var clientIp = sshClient.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(clientIp))
            {
                Environment.SetEnvironmentVariable(LanEnv.Client, clientIp);
            }
        }

        var hooksPath = Path.Combine(
                config.HooksRoot,
                repository.Id.ToString(CultureInfo.InvariantCulture))
            .Replace('\\', '/');

        // 用 GIT_CONFIG_COUNT 注入配置，而不是写 $HOME/.gitconfig。
        // 这里不能依赖 $HOME：LanGit 用 New-LocalUser 建的账户没有可用的用户配置文件，
        // Windows 每次登录都会分配一个临时配置文件（C:\Users\TEMP*），ProfSvc 还会把
        // ProfileList 注册项改名成 *.bak。结果就是 ~/.gitconfig 永远落在别处、读不到。
        // 环境注入与 $HOME 无关，也不受临时配置文件影响。
        Environment.SetEnvironmentVariable(LanEnv.GitConfigCount, "2");
        Environment.SetEnvironmentVariable(LanEnv.GitConfigKeyPrefix + "0", "core.hooksPath");
        Environment.SetEnvironmentVariable(LanEnv.GitConfigValuePrefix + "0", hooksPath);

        // 仓库由 Server（管理员）创建，而 SSH 会话以 lanssh 运行，Git 会判定 dubious ownership
        // 并直接拒绝服务。safe.directory 必须在这里兜底，不能指望 $HOME/.gitconfig。
        Environment.SetEnvironmentVariable(LanEnv.GitConfigKeyPrefix + "1", "safe.directory");
        Environment.SetEnvironmentVariable(LanEnv.GitConfigValuePrefix + "1", "*");

        // 明确禁止 Git 弹出凭据或交互提示，避免占住 SSH 通道。
        Environment.SetEnvironmentVariable("GIT_TERMINAL_PROMPT", "0");
    }

    /// <summary>
    /// 启动 Git 传输子进程。
    /// 标准流必须显式重定向并由本进程桥接：sshd 交给 Agent 的标准句柄不保证能被子进程继承，
    /// 让子进程直接继承会出现「git 已启动、进程还活着，但协议数据一个字节都不流动」的挂起。
    /// 早期实现依赖句柄继承，在 Windows OpenSSH 下实测会永久卡住。
    /// </summary>
    private static async Task<int> StartGitAsync(
        AgentConfig config,
        RepositoryRow repository,
        string operation)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = config.GitPath,
            // 工作目录用仓库自身的真实路径：存储位置可迁移，仓库未必落在默认根目录下。
            WorkingDirectory = Directory.Exists(repository.DiskPath)
                ? repository.DiskPath
                : config.RepoRoot,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        startInfo.ArgumentList.Add(operation);
        startInfo.ArgumentList.Add(repository.DiskPath);

        try
        {
            using var process = new Process { StartInfo = startInfo };
            process.Start();

            var toGit = BridgeAsync(Console.OpenStandardInput(), process.StandardInput.BaseStream, true);
            var fromGit = BridgeAsync(process.StandardOutput.BaseStream, Console.OpenStandardOutput(), false);
            var fromGitError = BridgeAsync(process.StandardError.BaseStream, Console.OpenStandardError(), false);

            await process.WaitForExitAsync().ConfigureAwait(false);

            // 输出方向必须排空：git 退出后管道里可能还有未读的协议数据，直接返回会丢包。
            await Task.WhenAll(fromGit, fromGitError).ConfigureAwait(false);
            // 输入方向由客户端决定何时断开，只给有限宽限，不能因为客户端不关连接而卡住退出。
            await Task.WhenAny(toGit, Task.Delay(2000)).ConfigureAwait(false);

            AgentLog.Info($"仓库 {repository.Name} 的 {operation} 结束，退出码 {process.ExitCode}。");
            return process.ExitCode;
        }
        catch (Exception ex)
        {
            AgentLog.Error($"启动 git {operation} 失败：{ex}");
            AgentHost.WriteError("Git 服务启动失败，请联系管理员。");
            return 1;
        }
    }

    /// <summary>
    /// 把 source 的字节原样搬到 destination。
    /// Git 传输是二进制协议，只能按字节搬运，不能经过任何文本编码转换。
    /// </summary>
    private static async Task BridgeAsync(Stream source, Stream destination, bool closeDestination)
    {
        var buffer = new byte[81920];
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                await destination.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // 对端提前断开、或进程退出导致管道被释放，都属于正常收尾，不影响退出码。
        }
        finally
        {
            if (closeDestination)
            {
                try
                {
                    // 关闭写入端，让 git 读到 EOF 并正常结束，而不是一直等更多输入。
                    destination.Close();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                }
            }
        }
    }

    [GeneratedRegex(
        @"^git(?:-|\s+)(?<op>upload-pack|receive-pack)\s+(?<path>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CommandRegex();
}
