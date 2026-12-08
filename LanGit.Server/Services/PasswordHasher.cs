using System.Security.Cryptography;

namespace LanGit.Server.Services;

/// <summary>
/// PBKDF2-SHA256 密码哈希。哈希格式自描述，便于后续增加迭代次数而不破坏旧数据。
/// </summary>
public static class PasswordHasher
{
    private const string Scheme = "PBKDF2-SHA256";
    private const int DefaultIterations = 150_000;
    private const int SaltSize = 16;
    private const int HashSize = 32;

    /// <summary>生成带随机盐的密码哈希。</summary>
    public static string Hash(string password, int iterations = DefaultIterations)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            password,
            salt,
            iterations,
            HashAlgorithmName.SHA256,
            HashSize);
        return string.Join(
            '$',
            Scheme,
            iterations.ToString(System.Globalization.CultureInfo.InvariantCulture),
            Convert.ToBase64String(salt),
            Convert.ToBase64String(hash));
    }

    /// <summary>校验密码；格式非法或哈希不匹配都返回 false。</summary>
    public static bool Verify(string password, string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored))
        {
            return false;
        }

        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != Scheme)
        {
            return false;
        }

        if (!int.TryParse(parts[1], out var iterations) || iterations <= 0)
        {
            return false;
        }

        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(
                password,
                salt,
                iterations,
                HashAlgorithmName.SHA256,
                expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>校验密码强度，返回错误文本；通过返回 null。</summary>
    public static string? ValidateStrength(string? password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 8)
        {
            return "密码长度至少 8 位。";
        }

        if (password.Length > 128)
        {
            return "密码长度不能超过 128 位。";
        }

        if (!password.Any(char.IsLetter) || !password.Any(char.IsDigit))
        {
            return "密码必须同时包含字母和数字。";
        }

        return null;
    }

    /// <summary>生成临时密码，保证同时包含字母与数字。</summary>
    public static string GenerateTemporaryPassword(int length = 14)
    {
        const string letters = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        const string digits = "23456789";
        const string all = letters + digits;
        var chars = new char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = all[RandomNumberGenerator.GetInt32(all.Length)];
        }

        // 明确放置至少一个字母与一个数字，避免极小概率生成不满足策略的密码。
        chars[0] = letters[RandomNumberGenerator.GetInt32(letters.Length)];
        chars[1] = digits[RandomNumberGenerator.GetInt32(digits.Length)];
        RandomNumberGenerator.Shuffle(chars);
        return new string(chars);
    }
}
