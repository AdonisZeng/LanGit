using System.Globalization;
using LanGit.Shared;

namespace LanGit.Core.Constants;

/// <summary>
/// Agent 与 Server 共享的环境变量、表名与时间格式约定。
/// 这些字符串跨越进程边界，修改必须同时更新两端。
/// </summary>
public static class LanEnv
{
    /// <summary>用户主键。</summary>
    public const string UserId = "LAN_GIT_USER_ID";

    /// <summary>登录名。</summary>
    public const string UserName = "LAN_GIT_USER_NAME";

    /// <summary>全局角色。</summary>
    public const string Role = "LAN_GIT_ROLE";

    /// <summary>仓库主键。</summary>
    public const string RepoId = "LAN_GIT_REPO_ID";

    /// <summary>仓库名。</summary>
    public const string RepoName = "LAN_GIT_REPO_NAME";

    /// <summary>本次使用的公钥主键。</summary>
    public const string KeyId = "LAN_GIT_KEY_ID";

    /// <summary>传输方向：upload-pack / receive-pack。</summary>
    public const string Operation = "LAN_GIT_OPERATION";

    /// <summary>客户端地址（来自 SSH_CLIENT）。</summary>
    public const string Client = "LAN_GIT_CLIENT";

    /// <summary>sshd 注入的原始命令。</summary>
    public const string OriginalCommand = "SSH_ORIGINAL_COMMAND";

    /// <summary>sshd 注入的客户端来源。</summary>
    public const string SshClient = "SSH_CLIENT";

    /// <summary>覆盖 Agent 配置路径，仅用于开发与测试。</summary>
    public const string AgentConfigOverride = "LAN_GIT_AGENT_CONFIG";

    /// <summary>Git 配置注入协议使用的变量。</summary>
    public const string GitConfigCount = "GIT_CONFIG_COUNT";

    /// <summary>Git 配置注入协议使用的键前缀。</summary>
    public const string GitConfigKeyPrefix = "GIT_CONFIG_KEY_";

    /// <summary>Git 配置注入协议使用的值前缀。</summary>
    public const string GitConfigValuePrefix = "GIT_CONFIG_VALUE_";
}

/// <summary>
/// 数据库表名。Agent 直接拼 SQL，必须与服务端 EF 模型保持一致。
/// </summary>
public static class LanTables
{
    /// <summary>用户表。</summary>
    public const string Users = "Users";

    /// <summary>SSH 公钥表。</summary>
    public const string SshKeys = "SshKeys";

    /// <summary>仓库表。</summary>
    public const string Repositories = "Repositories";

    /// <summary>仓库成员表。</summary>
    public const string RepoMembers = "RepoMembers";

    /// <summary>保护分支表。</summary>
    public const string ProtectedBranches = "ProtectedBranches";

    /// <summary>审计表。</summary>
    public const string AuditEntries = "AuditEntries";

    /// <summary>普通设置表。</summary>
    public const string Settings = "Settings";
}

/// <summary>
/// 统一时间格式：UTC、7 位小数、固定 Z 后缀，保证 TEXT 排序等价于时间排序。
/// </summary>
public static class LanTime
{
    /// <summary>数据库中存储的时间格式。</summary>
    public const string Format = "yyyy-MM-ddTHH:mm:ss.fffffffZ";

    /// <summary>返回当前 UTC 时间的规范文本。</summary>
    public static string NowText()
    {
        return DateTime.UtcNow.ToString(Format, CultureInfo.InvariantCulture);
    }

    /// <summary>把 UTC 时间转换为规范文本。</summary>
    public static string ToText(DateTime utc)
    {
        return utc.ToUniversalTime().ToString(Format, CultureInfo.InvariantCulture);
    }

    /// <summary>尝试解析数据库中的时间文本，失败时返回 <see langword="false"/>。</summary>
    public static bool TryParse(string? text, out DateTime utc)
    {
        return DateTime.TryParse(
            text,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out utc);
    }
}

/// <summary>
/// 仓库角色转换辅助，统一数据库字符串与枚举之间的映射。
/// </summary>
public static class RoleText
{
    /// <summary>把角色枚举转换为数据库/JWT 使用的文本。</summary>
    public static string ToText(UserRole role)
    {
        return role.ToString();
    }

    /// <summary>判断文本是否表示管理员。</summary>
    public static bool IsAdmin(string? role)
    {
        return string.Equals(role, nameof(UserRole.Admin), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>尝试解析角色文本。</summary>
    public static bool TryParse(string? text, out UserRole role)
    {
        return Enum.TryParse(text, ignoreCase: true, out role);
    }

    /// <summary>尝试解析成员级别文本。</summary>
    public static bool TryParseAccess(string? text, out RepoAccess access)
    {
        return Enum.TryParse(text, ignoreCase: true, out access);
    }
}
