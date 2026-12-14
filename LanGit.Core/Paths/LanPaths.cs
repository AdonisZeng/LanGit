using System.Text.Json;
using LanGit.Shared;

namespace LanGit.Core.Paths;

/// <summary>
/// 服务端目录布局。所有路径都由根目录派生，便于测试与迁移。
/// 路径字符串在跨进程传递时统一使用绝对路径。
/// </summary>
public sealed class LanPaths
{
    /// <summary>默认根目录：%ProgramData%\LanGit。</summary>
    private static readonly string DefaultRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "LanGit");

    /// <summary>使用指定根目录创建路径集合；为空时使用默认根目录。</summary>
    public LanPaths(string? root = null)
    {
        Root = string.IsNullOrWhiteSpace(root) ? DefaultRoot : Path.GetFullPath(root);
        ReposDir = Path.Combine(Root, "repos");
    }

    /// <summary>根目录。</summary>
    public string Root { get; }

    /// <summary>默认仓库根目录，即历史位置。</summary>
    public string DefaultReposDir => Path.Combine(Root, "repos");

    /// <summary>
    /// 裸仓库根目录。默认 &lt;根目录&gt;\repos，可在设置里改到其他磁盘。
    /// 已有仓库以数据库中的 DiskPath 为准，改路径本身不会搬动它们。
    /// </summary>
    public string ReposDir { get; private set; }

    /// <summary>迁移未完成时留下的旧仓库根目录；全部搬完后必须清空。</summary>
    public IReadOnlyList<string> LegacyReposRoots { get; private set; } = Array.Empty<string>();

    /// <summary>Agent 必须放行的仓库根目录集合：当前根目录 + 遗留根目录。</summary>
    public IReadOnlyList<string> RepoRoots
    {
        get
        {
            var roots = new List<string> { ReposDir };
            roots.AddRange(LegacyReposRoots);
            return roots;
        }
    }

    /// <summary>
    /// 设置仓库根目录与遗留根目录。
    /// 遗留根目录只应该在“部分仓库还没搬完”时出现：Agent 要放行旧位置，
    /// 否则这些仓库的 SSH 会话会被判为越界；全部搬完后清空，避免旧目录成为越权落盘点。
    /// </summary>
    public void SetReposRoot(string? reposRoot, IEnumerable<string>? legacyRoots = null)
    {
        // 配置可能被手工改坏：路径非法时回退默认位置，不能让一个坏字符串锁死整个服务。
        ReposDir = NormalizeDirectory(reposRoot) ?? DefaultReposDir;

        var legacy = new List<string>();
        foreach (var raw in legacyRoots ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var full = NormalizeDirectory(raw);
            if (full is null
                || string.Equals(full, ReposDir, StringComparison.OrdinalIgnoreCase)
                || legacy.Exists(x => string.Equals(x, full, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            legacy.Add(full);
        }

        LegacyReposRoots = legacy;
    }

    /// <summary>配置目录，含 config.json 与 secrets.dat，Agent 不可读。</summary>
    public string ConfigDir => Path.Combine(Root, "config");

    /// <summary>数据目录，含数据库、spool、锁与 Agent 日志。</summary>
    public string DataDir => Path.Combine(Root, "data");

    /// <summary>运行时目录，含 ssh-shell.cmd 与 agent.json。</summary>
    public string RuntimeDir => Path.Combine(Root, "runtime");

    /// <summary>外置 hooks 根目录。</summary>
    public string HooksDir => Path.Combine(Root, "hooks");

    /// <summary>服务端日志目录。</summary>
    public string LogsDir => Path.Combine(Root, "logs");

    /// <summary>升级备份目录。</summary>
    public string BackupDir => Path.Combine(Root, "backup");

    /// <summary>仓库回收目录。</summary>
    public string TrashDir => Path.Combine(Root, "trash");

    /// <summary>审计 spool 目录。</summary>
    public string SpoolDir => Path.Combine(DataDir, "spool");

    /// <summary>仓库会话锁目录。</summary>
    public string LocksDir => Path.Combine(DataDir, "locks");

    /// <summary>Agent 日志目录。</summary>
    public string AgentLogsDir => Path.Combine(DataDir, "logs");

    /// <summary>主数据库路径。</summary>
    public string DbPath => Path.Combine(DataDir, "lanssh.db");

    /// <summary>config.json 路径。</summary>
    public string ConfigPath => Path.Combine(ConfigDir, "config.json");

    /// <summary>DPAPI 凭据文件路径。</summary>
    public string SecretsPath => Path.Combine(ConfigDir, "secrets.dat");

    /// <summary>Agent 配置路径。</summary>
    public string AgentConfigPath => Path.Combine(RuntimeDir, "agent.json");

    /// <summary>SSH 强制命令 wrapper 路径。</summary>
    public string SshShellCmdPath => Path.Combine(RuntimeDir, "ssh-shell.cmd");

    /// <summary>指定 SSH 账户的 authorized_keys 路径。</summary>
    public string GetAuthorizedKeysPath(string sshUser)
    {
        return SshHomeResolver.GetAuthorizedKeysPath(sshUser);
    }

    /// <summary>
    /// 指定 SSH 账户的家目录，即 LanGit 创建并管理 ACL 的位置。
    /// <para>
    /// 不要用 sshd 的 ProfileList 解析结果：<c>New-LocalUser</c> 不写该注册项，
    /// 手工补上也会在账户首次 SSH 登录时被判为临时配置文件并删除，路径会来回漂移。
    /// 公钥的可见性改由 sshd 托管块的 <c>AuthorizedKeysFile</c> 绝对路径保证。
    /// </para>
    /// </summary>
    public static string GetUserProfilePath(string sshUser)
    {
        return SshHomeResolver.GetUserHomePath(sshUser);
    }

    /// <summary>
    /// 创建所有运行期目录，不设置 ACL。
    /// 仓库根目录可被迁到未挂载的移动盘或离线网络盘：这里不能让它的失败连累
    /// 配置、数据库与日志目录，否则服务会因为一块数据盘掉线而完全起不来。
    /// </summary>
    public void EnsureDirectories()
    {
        foreach (var dir in new[]
                 {
                     ConfigDir, DataDir, RuntimeDir, HooksDir, LogsDir,
                     BackupDir, TrashDir, SpoolDir, LocksDir, AgentLogsDir,
                 })
        {
            Directory.CreateDirectory(dir);
        }

        TryCreateDirectory(ReposDir);
        foreach (var legacy in LegacyReposRoots)
        {
            TryCreateDirectory(legacy);
        }
    }

    /// <summary>把配置里的路径转成绝对路径；空值或非法路径返回 null。</summary>
    private static string? NormalizeDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var trimmed = path.Trim();
        if (trimmed.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || !Path.IsPathFullyQualified(trimmed))
        {
            // 仓库根目录必须是绝对路径：相对路径会随启动目录漂移，等于把仓库放到了不可预期的位置。
            return null;
        }

        try
        {
            return Path.GetFullPath(trimmed);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>尝试创建目录；失败时留给上层在真正需要时报告具体路径。</summary>
    private static void TryCreateDirectory(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch
        {
            // 具体失败在创建仓库、迁移或健康检查时暴露，界面能给出可操作的提示。
        }
    }
}

/// <summary>
/// config\config.json 内容。只保存非敏感配置，敏感数据在 secrets.dat。
/// </summary>
public sealed class LanServerConfig
{
    /// <summary>API 监听端口。</summary>
    public int ApiPort { get; set; } = LanGitConstants.DefaultApiPort;

    /// <summary>API 绑定地址，默认监听所有网卡。</summary>
    public string ApiBindAddress { get; set; } = "0.0.0.0";

    /// <summary>SSH 端口。</summary>
    public int SshPort { get; set; } = LanGitConstants.DefaultSshPort;

    /// <summary>SSH 专用账户名。</summary>
    public string SshUser { get; set; } = LanGitConstants.DefaultSshUser;

    /// <summary>git.exe 绝对路径；为空时自动探测。</summary>
    public string GitPath { get; set; } = string.Empty;

    /// <summary>仓库存储根目录；为空表示默认的 &lt;根目录&gt;\repos。</summary>
    public string ReposRoot { get; set; } = string.Empty;

    /// <summary>迁移未完成时仍在使用的旧仓库根目录；全部搬完后会被清空。</summary>
    public List<string> LegacyReposRoots { get; set; } = new();

    /// <summary>是否已完成首次配置。</summary>
    public bool Configured { get; set; }

    /// <summary>最近一次应用 SSH 配置的时间。</summary>
    public string? LastConfiguredAt { get; set; }

    /// <summary>
    /// 是否允许开发者（非管理员）新建仓库。
    /// 开发者建仓的唯一用途是把本地已有仓库发布到服务端，建成后自动成为该仓库的 Maintainer。
    /// </summary>
    public bool AllowDeveloperCreateRepository { get; set; } = true;

    /// <summary>是否启用开机自启。</summary>
    public bool AutoStart { get; set; }

    /// <summary>SSH 配置托管块是否已应用。</summary>
    public bool SshConfigured { get; set; }

    /// <summary>管理界面主题：Dark 或 Light；为空按 Dark 处理。</summary>
    public string Theme { get; set; } = "Dark";

    /// <summary>复制当前配置，避免调用方意外修改共享实例。</summary>
    public LanServerConfig Clone()
    {
        return (LanServerConfig)MemberwiseClone();
    }
}

/// <summary>
/// runtime\agent.json 内容。仅包含 Agent 所需的路径，不含任何秘密。
/// </summary>
public sealed class AgentConfig
{
    /// <summary>主数据库路径。</summary>
    public string DbPath { get; set; } = string.Empty;

    /// <summary>git.exe 路径。</summary>
    public string GitPath { get; set; } = string.Empty;

    /// <summary>裸仓库根目录（新建仓库落盘位置）。</summary>
    public string RepoRoot { get; set; } = string.Empty;

    /// <summary>
    /// Agent 允许访问的全部仓库根目录。旧版本没有该字段，缺失时回退到 <see cref="RepoRoot"/>。
    /// </summary>
    public string[] RepoRoots { get; set; } = Array.Empty<string>();

    /// <summary>外置 hooks 根目录。</summary>
    public string HooksRoot { get; set; } = string.Empty;

    /// <summary>审计 spool 目录。</summary>
    public string SpoolRoot { get; set; } = string.Empty;

    /// <summary>会话锁目录。</summary>
    public string LocksRoot { get; set; } = string.Empty;

    /// <summary>Agent 日志目录。</summary>
    public string LogDirectory { get; set; } = string.Empty;

    /// <summary>SSH 账户名，仅用于日志。</summary>
    public string SshUser { get; set; } = LanGitConstants.DefaultSshUser;

    /// <summary>按目录布局构造 Agent 配置。</summary>
    public static AgentConfig FromPaths(LanPaths paths, string gitPath, string sshUser)
    {
        return new AgentConfig
        {
            DbPath = paths.DbPath,
            GitPath = gitPath,
            RepoRoot = paths.ReposDir,
            RepoRoots = paths.RepoRoots.ToArray(),
            HooksRoot = paths.HooksDir,
            SpoolRoot = paths.SpoolDir,
            LocksRoot = paths.LocksDir,
            LogDirectory = paths.AgentLogsDir,
            SshUser = sshUser,
        };
    }

    /// <summary>
    /// 取本次进程允许访问的仓库根目录集合。
    /// 旧版 agent.json 没有 RepoRoots，缺失时回退到单一的 RepoRoot，保证升级后仍能正常推送。
    /// </summary>
    public IReadOnlyList<string> GetRepoRoots()
    {
        if (RepoRoots is { Length: > 0 })
        {
            return RepoRoots;
        }

        return string.IsNullOrWhiteSpace(RepoRoot) ? Array.Empty<string>() : new[] { RepoRoot };
    }

    /// <summary>从磁盘加载配置；路径可通过环境变量覆盖，便于测试。</summary>
    public static AgentConfig Load(LanPaths paths)
    {
        var overridePath = Environment.GetEnvironmentVariable(
            LanGit.Core.Constants.LanEnv.AgentConfigOverride);
        var configPath = string.IsNullOrWhiteSpace(overridePath) ? paths.AgentConfigPath : overridePath;
        var json = File.ReadAllText(configPath);
        return JsonSerializer.Deserialize<AgentConfig>(json, LanJson.Options)
               ?? throw new InvalidOperationException("agent.json 内容为空。");
    }

    /// <summary>以原子替换方式保存配置。</summary>
    public void Save(string configPath)
    {
        var dir = Path.GetDirectoryName(configPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = configPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, LanJson.Options));
        File.Move(temp, configPath, overwrite: true);
    }
}

/// <summary>
/// 跨进程 JSON 序列化选项。统一 camelCase 与缩进，便于人工排查。
/// </summary>
public static class LanJson
{
    /// <summary>共享的 JSON 选项实例，只读使用。</summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };
}
