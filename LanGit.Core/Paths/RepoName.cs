using System.Text.RegularExpressions;

namespace LanGit.Core.Paths;

/// <summary>
/// 仓库名规范化与白名单校验。
/// 输入可能来自 HTTP、SSH 路径或命令行，必须在拼路径前统一归一化。
/// </summary>
public static partial class RepoName
{
    /// <summary>仓库名最大长度。</summary>
    public const int MaxLength = 64;

    /// <summary>Windows 设备保留名（忽略大小写，按首个点号前的词干判断）。</summary>
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "CONIN$", "CONOUT$",
    };

    /// <summary>
    /// 把 SSH_ORIGINAL_COMMAND 中的路径或 HTTP 提交的名称归一化为仓库名。
    /// 归一化规则：去引号、反斜杠转正斜杠、去前导斜杠、去尾部 .git。
    /// </summary>
    public static bool TryNormalize(string? input, out string name, out string? error)
    {
        name = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(input))
        {
            error = "仓库名不能为空。";
            return false;
        }

        var raw = input.Trim();
        // Git 通过 SSH 调用时会把路径包在单引号里；HTTP 调用方可能包一层双引号。
        raw = raw.Trim('"', '\'');
        raw = raw.Replace('\\', '/').TrimStart('/');

        if (raw.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            raw = raw[..^4];
        }

        if (raw.Length == 0)
        {
            error = "仓库名不能为空。";
            return false;
        }

        if (raw.Length > MaxLength)
        {
            error = $"仓库名最长 {MaxLength} 个字符。";
            return false;
        }

        if (raw.Contains('/'))
        {
            error = "仓库名不能包含路径分隔符。";
            return false;
        }

        if (raw.EndsWith('.') || raw.EndsWith(' '))
        {
            error = "仓库名结尾不能是点或空格。";
            return false;
        }

        if (raw is "." or "..")
        {
            error = "仓库名不能是相对路径。";
            return false;
        }

        if (!NameRegex().IsMatch(raw))
        {
            error = "仓库名只能包含字母、数字、点、下划线和连字符，且必须以字母或数字开头。";
            return false;
        }

        var stem = raw.Split('.')[0];
        if (ReservedNames.Contains(stem))
        {
            error = $"“{stem}”是 Windows 保留设备名，不能作为仓库名。";
            return false;
        }

        name = raw;
        return true;
    }

    /// <summary>
    /// 构造裸仓库绝对路径，并验证结果仍位于仓库根目录下，防止路径穿越。
    /// </summary>
    public static string BuildRepoPath(string repoRoot, string name)
    {
        var root = Path.GetFullPath(repoRoot);
        var full = Path.GetFullPath(Path.Combine(root, name + ".git"));
        if (!IsUnderRoot(root, full))
        {
            throw new InvalidOperationException("仓库路径超出仓库根目录。");
        }

        return full;
    }

    /// <summary>判断路径是否位于指定根目录下（大小写不敏感）。</summary>
    public static bool IsUnderRoot(string root, string path)
    {
        if (string.IsNullOrWhiteSpace(root))
        {
            return false;
        }

        var normalizedRoot = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedPath = Path.GetFullPath(path)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        // 根目录本身也算在范围内：迁移期间会把单个仓库目录登记成放行根目录。
        if (string.Equals(normalizedPath, normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return normalizedPath.StartsWith(
            normalizedRoot + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 判断路径是否位于任意一个允许的根目录下。
    /// 仓库存储位置可迁移，旧位置与新位置可能同时存在仓库，因此校验必须按集合而非单一根目录。
    /// </summary>
    public static bool IsUnderAnyRoot(IEnumerable<string>? roots, string path)
    {
        if (roots is null)
        {
            return false;
        }

        foreach (var root in roots)
        {
            if (!string.IsNullOrWhiteSpace(root) && IsUnderRoot(root, path))
            {
                return true;
            }
        }

        return false;
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex NameRegex();
}
