using System.Globalization;

namespace LanGit.Shared.Updates;

/// <summary>
/// 轻量 SemVer 版本号，用于比较 GitHub Release tag 与当前程序版本。
/// 只实现更新检查需要的语义：主/次/修订号、预发布标识；构建元数据不参与比较。
/// </summary>
public readonly struct SemanticVersion : IComparable<SemanticVersion>, IEquatable<SemanticVersion>
{
    private readonly string? _preRelease;

    /// <summary>创建版本号。</summary>
    public SemanticVersion(int major, int minor, int patch, string? preRelease = null)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        _preRelease = string.IsNullOrWhiteSpace(preRelease) ? null : preRelease;
    }

    /// <summary>主版本号。</summary>
    public int Major { get; }

    /// <summary>次版本号。</summary>
    public int Minor { get; }

    /// <summary>修订号。</summary>
    public int Patch { get; }

    /// <summary>预发布标识；为空表示正式版。</summary>
    public string? PreRelease => _preRelease;

    /// <summary>解析版本号；允许可选的 v 前缀，最多三段数字。</summary>
    public static bool TryParse(string? text, out SemanticVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var value = text.Trim();
        if (value.StartsWith('v') || value.StartsWith('V'))
        {
            value = value[1..];
        }

        // SemVer 允许 +build 元数据，但它不参与优先级比较，直接丢弃。
        var plus = value.IndexOf('+');
        if (plus >= 0)
        {
            value = value[..plus];
        }

        string? preRelease = null;
        var dash = value.IndexOf('-');
        if (dash >= 0)
        {
            preRelease = value[(dash + 1)..];
            value = value[..dash];
            if (preRelease.Length == 0 || preRelease.Split('.').Any(x => x.Length == 0))
            {
                return false;
            }
        }

        var parts = value.Split('.');
        if (parts.Length is < 1 or > 3)
        {
            return false;
        }

        var numbers = new int[3];
        for (var i = 0; i < parts.Length; i++)
        {
            // 只用纯数字，避免 "1.0.x" 或带符号的版本被误认为合法。
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])
                || numbers[i] < 0)
            {
                return false;
            }
        }

        version = new SemanticVersion(numbers[0], numbers[1], numbers[2], preRelease);
        return true;
    }

    /// <summary>解析版本号，失败时抛出 FormatException。</summary>
    public static SemanticVersion Parse(string text)
    {
        return TryParse(text, out var version)
            ? version
            : throw new FormatException($"不是合法的版本号：{text}");
    }

    /// <summary>按 SemVer 优先级比较；正式版高于同号预发布版。</summary>
    public int CompareTo(SemanticVersion other)
    {
        var result = Major.CompareTo(other.Major);
        if (result != 0)
        {
            return result;
        }

        result = Minor.CompareTo(other.Minor);
        if (result != 0)
        {
            return result;
        }

        result = Patch.CompareTo(other.Patch);
        if (result != 0)
        {
            return result;
        }

        if (PreRelease is null && other.PreRelease is null)
        {
            return 0;
        }

        if (PreRelease is null)
        {
            return 1;
        }

        if (other.PreRelease is null)
        {
            return -1;
        }

        return ComparePreRelease(PreRelease, other.PreRelease);
    }

    /// <inheritdoc />
    public bool Equals(SemanticVersion other) => CompareTo(other) == 0;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is SemanticVersion other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, _preRelease);

    /// <inheritdoc />
    public override string ToString()
    {
        var core = $"{Major}.{Minor}.{Patch}";
        return PreRelease is null ? core : core + "-" + PreRelease;
    }

    /// <summary>大于比较。</summary>
    public static bool operator >(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) > 0;

    /// <summary>小于比较。</summary>
    public static bool operator <(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) < 0;

    /// <summary>大于等于比较。</summary>
    public static bool operator >=(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) >= 0;

    /// <summary>小于等于比较。</summary>
    public static bool operator <=(SemanticVersion left, SemanticVersion right) => left.CompareTo(right) <= 0;

    private static int ComparePreRelease(string left, string right)
    {
        var leftParts = left.Split('.');
        var rightParts = right.Split('.');
        var length = Math.Min(leftParts.Length, rightParts.Length);
        for (var i = 0; i < length; i++)
        {
            var leftIsNumber = int.TryParse(
                leftParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var leftNumber);
            var rightIsNumber = int.TryParse(
                rightParts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var rightNumber);

            int result;
            if (leftIsNumber && rightIsNumber)
            {
                result = leftNumber.CompareTo(rightNumber);
            }
            else if (leftIsNumber)
            {
                // SemVer 规定数字标识低于字母数字标识。
                result = -1;
            }
            else if (rightIsNumber)
            {
                result = 1;
            }
            else
            {
                result = string.CompareOrdinal(leftParts[i], rightParts[i]);
            }

            if (result != 0)
            {
                return result;
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }
}
