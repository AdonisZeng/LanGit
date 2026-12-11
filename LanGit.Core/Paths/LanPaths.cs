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
    }

    /// <summary>根目录。</summary>
    public string Root { get; }

    /// <summary>配置目录，含 config.json 与 secrets.dat，Agent 不可读。</summary>
    public string ConfigDir => Path.Combine(Root, "config");

    /// <summary>数据目录，含数据库、spool、锁与 Agent 日志。</summary>
    public string DataDir => Path.Combine(Root, "data");

    /// <summary>运行时目录，含 ssh-shell.cmd 与 agent.json。</summary>
    public string RuntimeDir => Path.Combine(Root, "runtime");

    /// <summary>外置 hooks 根目录。</summary>
    public string HooksDir => Path.Combine(Root, "hooks");

    /// <summary>裸仓库根目录。</summary>
    public string ReposDir => Path.Combine(Root, "repos");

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
        return Path.Combine(GetUserProfilePath(sshUser), ".ssh", "authorized_keys");
    }

    /// <summary>指定 SSH 账户的用户目录。</summary>
    public static string GetUserProfilePath(string sshUser)
    {
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        return Path.Combine(systemDrive, "Users", sshUser);
    }

    /// <summary>创建所有运行期目录，不设置 ACL。</summary>
    public void EnsureDirectories()
    {
        foreach (var dir in new[]
                 {
                     ConfigDir, DataDir, RuntimeDir, HooksDir, ReposDir, LogsDir,
                     BackupDir, TrashDir, SpoolDir, LocksDir, AgentLogsDir,
                 })
        {
            Directory.CreateDirectory(dir);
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

    /// <summary>是否已完成首次配置。</summary>
    public bool Configured { get; set; }

    /// <summary>最近一次应用 SSH 配置的时间。</summary>
    public string? LastConfiguredAt { get; set; }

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

    /// <summary>裸仓库根目录。</summary>
    public string RepoRoot { get; set; } = string.Empty;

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
            HooksRoot = paths.HooksDir,
            SpoolRoot = paths.SpoolDir,
            LocksRoot = paths.LocksDir,
            LogDirectory = paths.AgentLogsDir,
            SshUser = sshUser,
        };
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
