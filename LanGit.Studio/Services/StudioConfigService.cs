using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LanGit.Shared.Diagnostics;

namespace LanGit.Studio.Services;

/// <summary>
/// 客户端本地配置。只保存服务器地址、本地仓库路径与 Git 身份；
/// Token 单独使用 DPAPI 加密保存在 session.bin。
/// </summary>
public sealed class StudioConfig
{
    /// <summary>最近使用的服务器地址。</summary>
    public string ServerUrl { get; set; } = string.Empty;

    /// <summary>最近登录的用户名，仅用于预填。</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>本地已打开的仓库路径。</summary>
    public List<string> LocalRepositories { get; set; } = new();

    /// <summary>提交作者名。</summary>
    public string GitName { get; set; } = string.Empty;

    /// <summary>提交作者邮箱。</summary>
    public string GitEmail { get; set; } = string.Empty;

    /// <summary>git.exe 路径；为空时自动探测。</summary>
    public string GitPath { get; set; } = string.Empty;

    /// <summary>SSH 私钥路径。</summary>
    public string SshPrivateKeyPath { get; set; } = string.Empty;

    /// <summary>SSH 公钥路径。</summary>
    public string SshPublicKeyPath { get; set; } = string.Empty;

    /// <summary>界面主题：Dark 或 Light；为空按 Dark 处理。</summary>
    public string Theme { get; set; } = "Dark";

    /// <summary>
    /// 上次发布本地仓库时创建的远端名（通常是 lanssh）。
    /// 仓库已有 GitHub 远端时用它避免 push/pull 误走 GitHub。
    /// </summary>
    public string PreferredRemoteName { get; set; } = string.Empty;

    /// <summary>深拷贝，避免对话框取消时污染全局配置。</summary>
    public StudioConfig Clone()
    {
        return new StudioConfig
        {
            ServerUrl = ServerUrl,
            UserName = UserName,
            LocalRepositories = new List<string>(LocalRepositories),
            GitName = GitName,
            GitEmail = GitEmail,
            GitPath = GitPath,
            SshPrivateKeyPath = SshPrivateKeyPath,
            SshPublicKeyPath = SshPublicKeyPath,
            Theme = Theme,
            PreferredRemoteName = PreferredRemoteName,
        };
    }
}

/// <summary>DPAPI 加密的会话内容。</summary>
public sealed class SessionData
{
    /// <summary>服务器地址。</summary>
    public string ServerUrl { get; set; } = string.Empty;

    /// <summary>用户名。</summary>
    public string UserName { get; set; } = string.Empty;

    /// <summary>JWT。</summary>
    public string Token { get; set; } = string.Empty;
}

/// <summary>
/// 配置、会话与 known_hosts 的本地存储。
/// 所有文件位于 %APPDATA%\LanGit；Token 用 DPAPI CurrentUser 加密。
/// </summary>
public sealed class StudioConfigService
{
    private static readonly byte[] SessionEntropy = Encoding.UTF8.GetBytes("LanGit.Studio.Session.v1");
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    /// <summary>创建配置服务。</summary>
    public StudioConfigService()
    {
        Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "LanGit");
        Directory.CreateDirectory(Root);
        EnsureSshDefaults();
    }

    /// <summary>配置根目录。</summary>
    public string Root { get; }

    /// <summary>当前配置。</summary>
    public StudioConfig Config { get; private set; } = new();

    /// <summary>known_hosts 路径。</summary>
    public string KnownHostsPath => Path.Combine(Root, "known_hosts");

    private string ConfigPath => Path.Combine(Root, "studio.json");

    private string SessionPath => Path.Combine(Root, "session.bin");

    /// <summary>加载配置；不存在时生成默认配置并确保密钥路径。</summary>
    public void Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                Config = JsonSerializer.Deserialize<StudioConfig>(json, JsonOptions) ?? new StudioConfig();
            }
        }
        catch
        {
            // 配置损坏时退回默认值，用户重新登录与设置即可恢复。
            Config = new StudioConfig();
        }

        EnsureSshDefaults();
        if (!File.Exists(KnownHostsPath))
        {
            File.WriteAllText(KnownHostsPath, string.Empty);
        }
    }

    /// <summary>保存配置，采用原子替换。</summary>
    public void Save()
    {
        Directory.CreateDirectory(Root);
        var temp = ConfigPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(Config, JsonOptions));
        File.Move(temp, ConfigPath, overwrite: true);
    }

    /// <summary>读取并解密会话；文件不存在或损坏返回 null。</summary>
    public SessionData? LoadSession()
    {
        try
        {
            if (!File.Exists(SessionPath))
            {
                return null;
            }

            var encrypted = File.ReadAllBytes(SessionPath);
            var plain = ProtectedData.Unprotect(encrypted, SessionEntropy, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<SessionData>(plain, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>加密并保存会话。</summary>
    public void SaveSession(SessionData session)
    {
        Directory.CreateDirectory(Root);
        var plain = JsonSerializer.SerializeToUtf8Bytes(session, JsonOptions);
        var encrypted = ProtectedData.Protect(plain, SessionEntropy, DataProtectionScope.CurrentUser);
        var temp = SessionPath + ".tmp";
        File.WriteAllBytes(temp, encrypted);
        File.Move(temp, SessionPath, overwrite: true);
    }

    /// <summary>删除会话文件。</summary>
    public void ClearSession()
    {
        try
        {
            if (File.Exists(SessionPath))
            {
                File.Delete(SessionPath);
            }
        }
        catch
        {
            // 删除失败不影响下次登录覆盖。
        }
    }

    /// <summary>清空已信任的服务器主机指纹，下次连接需要重新确认。</summary>
    public void ClearKnownHosts()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(KnownHostsPath, string.Empty);
    }

    /// <summary>补齐密钥路径默认值。</summary>
    private void EnsureSshDefaults()
    {
        var sshDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".ssh");
        if (string.IsNullOrWhiteSpace(Config.SshPrivateKeyPath))
        {
            Config.SshPrivateKeyPath = Path.Combine(sshDir, "lanssh_rsa");
        }

        if (string.IsNullOrWhiteSpace(Config.SshPublicKeyPath))
        {
            Config.SshPublicKeyPath = Config.SshPrivateKeyPath + ".pub";
        }
    }
}
