using System.Security;
using System.Security.Principal;
using Microsoft.Win32;

namespace LanGit.Core.Paths;

/// <summary>
/// 解析 Windows OpenSSH 实际使用的用户家目录，并给出与该解析一致的 authorized_keys 路径。
/// <para>
/// sshd 的 <c>pwd.c</c> 用 <c>HKLM\...\ProfileList\&lt;SID&gt;\ProfileImagePath</c> 作为家目录，
/// 该键缺失或读取失败时回退到 <c>GetWindowsDirectoryW()</c>（通常是 <c>C:\Windows</c>）。
/// <c>New-LocalUser</c> 不创建这个键——只有交互式登录才会——所以 LanGit 创建的 SSH 账户
/// 默认没有家目录注册项：公钥若只写进 <c>C:\Users\&lt;用户&gt;\.ssh</c>，sshd 永远读不到，
/// 表现为“公钥明明存在却始终 Permission denied”，而账户、目录、ACL 全部正常。
/// </para>
/// <para>
/// 更麻烦的是，即使手工补上注册项，Windows 也会在账户首次 SSH 登录时把它判为临时配置文件
/// （<c>C:\Users\TEMP</c>）并删除注册项，于是“修好一次、下次又坏”。
/// 所以这里不再依赖家目录解析来定位公钥，而是统一由 sshd 托管块里的
/// <c>AuthorizedKeysFile</c> 绝对路径指定，见 <see cref="ToSshdPath"/>。
/// </para>
/// </summary>
public static class SshHomeResolver
{
    private const string ProfileListKey =
        @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";

    /// <summary>
    /// 账户的家目录。统一取 <c>%SystemDrive%\Users\&lt;用户&gt;</c>：
    /// 这是 LanGit 自己创建并管理 ACL 的位置，也是 <c>AuthorizedKeysFile</c> 指向的位置。
    /// </summary>
    public static string GetUserHomePath(string userName)
    {
        var systemDrive = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
        return Path.Combine(systemDrive, "Users", userName);
    }

    /// <summary>sshd 在配置文件缺失时使用的回退家目录，仅用于诊断信息。</summary>
    public static string GetWindowsDirectoryPath()
    {
        return Environment.GetFolderPath(Environment.SpecialFolder.Windows);
    }

    /// <summary>
    /// 账户的 authorized_keys 路径。sshd 通过托管块的 <c>AuthorizedKeysFile</c> 直接读这里，
    /// 不经过家目录解析，因此账户有没有 ProfileList 注册项都不影响结果。
    /// </summary>
    public static string GetAuthorizedKeysPath(string userName)
    {
        return Path.Combine(GetUserHomePath(userName), ".ssh", "authorized_keys");
    }

    /// <summary>
    /// 转成 sshd 配置可用的路径：统一正斜杠，避免反斜杠在 sshd_config 中被当作转义符。
    /// </summary>
    public static string ToSshdPath(string path)
    {
        return path.Replace('\\', '/');
    }

    /// <summary>
    /// 读取已注册的家目录，仅用于诊断。返回 false 表示 sshd 的默认家目录解析会落到 Windows 目录。
    /// 这不再影响公钥可用性（<c>AuthorizedKeysFile</c> 已是绝对路径），但会让
    /// <c>~</c> 展开与 <c>%h</c> 指向错误位置，值得在日志里提示。
    /// </summary>
    public static bool TryGetProfileImagePath(string userName, out string path)
    {
        path = string.Empty;
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(userName))
        {
            return false;
        }

        var sid = TryGetSid(userName);
        if (sid is null)
        {
            return false;
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey($"{ProfileListKey}\\{sid}");
            if (key?.GetValue("ProfileImagePath") is not string raw || string.IsNullOrWhiteSpace(raw))
            {
                return false;
            }

            // sshd 会先展开 %SystemDrive% 这类环境变量；展开为空或非绝对路径同样算读取失败。
            var expanded = Environment.ExpandEnvironmentVariables(raw);
            if (string.IsNullOrWhiteSpace(expanded) || !Path.IsPathFullyQualified(expanded))
            {
                return false;
            }

            path = expanded.TrimEnd('\\');
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or SecurityException)
        {
            return false;
        }
    }

    /// <summary>把账户名解析为 SID 字符串；账户不存在时返回 null。</summary>
    private static string? TryGetSid(string userName)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var sid = new NTAccount(userName).Translate(typeof(SecurityIdentifier));
            return sid?.Value;
        }
        catch (Exception ex) when (ex is IdentityNotMappedException or SystemException)
        {
            return null;
        }
    }
}
