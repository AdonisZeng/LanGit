using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace LanGit.Core.Security;

/// <summary>
/// 规范化后的 SSH 公钥信息。指纹用于唯一约束与展示。
/// </summary>
public sealed record SshPublicKeyInfo(string KeyType, string Base64, string Normalized, string Fingerprint);

/// <summary>
/// SSH 公钥解析与指纹计算。
/// 只接受 OpenSSH 线格式的公钥，不做私钥处理。
/// </summary>
public static class SshPublicKeyParser
{
    /// <summary>允许的公钥类型。ed25519 与 ECDSA 仅作为接收方兼容，客户端主用 RSA。</summary>
    private static readonly HashSet<string> AllowedTypes = new(StringComparer.Ordinal)
    {
        "ssh-rsa",
        "ssh-ed25519",
        "ecdsa-sha2-nistp256",
        "ecdsa-sha2-nistp384",
        "ecdsa-sha2-nistp521",
    };

    /// <summary>
    /// 解析一行 OpenSSH 公钥。成功时返回规范化文本与 SHA256 指纹。
    /// </summary>
    public static bool TryParse(string? text, out SshPublicKeyInfo key, out string? error)
    {
        key = null!;
        error = null;

        if (string.IsNullOrWhiteSpace(text))
        {
            error = "公钥内容不能为空。";
            return false;
        }

        var trimmed = text.Trim();
        // 上传方可能附带多行；一期只接受单行公钥。
        if (trimmed.Contains('\n') || trimmed.Contains('\r'))
        {
            error = "一次只能上传一把公钥。";
            return false;
        }

        var parts = trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            error = "公钥格式应为“类型 base64”。";
            return false;
        }

        var keyType = parts[0];
        if (!AllowedTypes.Contains(keyType))
        {
            error = $"不支持的公钥类型：{keyType}。";
            return false;
        }

        byte[] blob;
        try
        {
            blob = Convert.FromBase64String(parts[1]);
        }
        catch (FormatException)
        {
            error = "公钥 base64 内容不合法。";
            return false;
        }

        if (blob.Length < 8 || blob.Length > 16 * 1024)
        {
            error = "公钥内容长度不合法。";
            return false;
        }

        // 线格式首字段必须是算法名；不匹配说明类型与内容被拼接伪造。
        var algorithm = ReadSshString(blob, 0, out var next);
        if (algorithm is null || next <= 0 ||
            !string.Equals(algorithm, keyType, StringComparison.Ordinal))
        {
            error = "公钥类型与内容不匹配。";
            return false;
        }

        var base64 = Convert.ToBase64String(blob);
        var fingerprint = "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');
        key = new SshPublicKeyInfo(keyType, base64, keyType + " " + base64, fingerprint);
        return true;
    }

    /// <summary>
    /// 读取 SSH 线格式中的一个字符串字段，用于校验公钥结构。
    /// 返回 null 表示数据被截断。
    /// </summary>
    private static string? ReadSshString(byte[] data, int offset, out int nextOffset)
    {
        nextOffset = -1;
        if (offset + 4 > data.Length)
        {
            return null;
        }

        var length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));
        if (length == 0 || length > 1024 || offset + 4 + length > data.Length)
        {
            return null;
        }

        nextOffset = offset + 4 + (int)length;
        return Encoding.ASCII.GetString(data, offset + 4, (int)length);
    }
}
