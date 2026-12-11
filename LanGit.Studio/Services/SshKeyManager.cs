using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using LanGit.Shared.Diagnostics;

namespace LanGit.Studio.Services;

/// <summary>
/// 托管生成与加载客户端 SSH 密钥。使用 .NET RSA 生成 3072 位密钥，
/// 私钥为 PKCS#1 PEM，公钥为 OpenSSH 格式，不依赖 ssh-keygen。
/// </summary>
public static class SshKeyManager
{
    /// <summary>
    /// 确保私钥与公钥存在。私钥已存在但公钥缺失时会从私钥重建公钥；
    /// 私钥无法解析时抛出异常，绝不静默覆盖已有密钥。
    /// </summary>
    public static void EnsureKeyPair(string privatePath, string publicPath)
    {
        var directory = Path.GetDirectoryName(privatePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        if (File.Exists(privatePath))
        {
            using var existing = RSA.Create();
            try
            {
                existing.ImportFromPem(File.ReadAllText(privatePath));
            }
            catch (Exception ex)
            {
                AppLog.Error("现有 SSH 私钥无法解析：" + privatePath, ex);
                throw new InvalidOperationException(
                    "现有 SSH 私钥无法读取，请备份并删除后重试：" + ex.Message, ex);
            }

            if (!File.Exists(publicPath))
            {
                File.WriteAllText(publicPath, BuildPublicKeyLine(existing), Encoding.ASCII);
                AppLog.Info("由现有私钥重建公钥：" + publicPath);
            }

            RestrictPrivateKeyAcl(privatePath);
            return;
        }

        using var rsa = RSA.Create(3072);
        var pem = rsa.ExportRSAPrivateKeyPem();
        File.WriteAllText(privatePath, pem, Encoding.ASCII);
        File.WriteAllText(publicPath, BuildPublicKeyLine(rsa), Encoding.ASCII);
        RestrictPrivateKeyAcl(privatePath);
        AppLog.Info("已生成新的 SSH 密钥对：" + privatePath);
    }

    /// <summary>读取公钥文件内容。</summary>
    public static string ReadPublicKeyLine(string publicPath)
    {
        return File.ReadAllText(publicPath).Trim();
    }

    /// <summary>计算本地公钥的 SHA256 指纹（与服务端算法一致）。</summary>
    public static string ComputeFingerprint(string publicKeyLine)
    {
        var parts = publicKeyLine.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            throw new ArgumentException("公钥格式不合法。");
        }

        var blob = Convert.FromBase64String(parts[1]);
        return "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');
    }

    /// <summary>
    /// 确保本地公钥已上传。已存在相同启用公钥时直接返回；
    /// 管理员吊销、达到上限等错误会抛给调用方展示。
    /// </summary>
    public static async Task EnsureUploadedAsync(
        ApiClient api,
        string publicPath,
        string title,
        CancellationToken cancellationToken = default)
    {
        var line = ReadPublicKeyLine(publicPath);
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            throw new InvalidOperationException("本地公钥文件格式不合法。");
        }

        var normalized = parts[0] + " " + parts[1];
        var keys = await api.GetKeysAsync(cancellationToken).ConfigureAwait(false);
        if (keys.Any(k => k.IsActive && string.Equals(k.PublicKey, normalized, StringComparison.Ordinal)))
        {
            return;
        }

        try
        {
            await api.AddKeyAsync(title, line, cancellationToken).ConfigureAwait(false);
        }
        catch (ApiClientException ex) when (ex.Code == Shared.ApiErrorCodes.KeyDuplicate)
        {
            // 服务端已存在同指纹公钥，视为成功。
        }
    }

    /// <summary>把 RSA 公钥编码为 ssh-rsa 单行文本。</summary>
    private static string BuildPublicKeyLine(RSA rsa)
    {
        var parameters = rsa.ExportParameters(includePrivateParameters: false);
        using var blob = new MemoryStream();
        WriteSshString(blob, "ssh-rsa");
        WriteSshMpint(blob, parameters.Exponent!);
        WriteSshMpint(blob, parameters.Modulus!);
        var base64 = Convert.ToBase64String(blob.ToArray());
        var comment = Environment.UserName + "@" + Environment.MachineName;
        return $"ssh-rsa {base64} {comment}";
    }

    /// <summary>写入 SSH 线格式字符串。</summary>
    private static void WriteSshString(Stream stream, string value)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)bytes.Length);
        stream.Write(length);
        stream.Write(bytes);
    }

    /// <summary>写入 SSH mpint：大端整数，最高位为 1 时补 0 前缀。</summary>
    private static void WriteSshMpint(Stream stream, byte[] value)
    {
        var start = 0;
        while (start < value.Length - 1 && value[start] == 0)
        {
            start++;
        }

        var trimmed = value.AsSpan(start);
        var needsPrefix = (trimmed[0] & 0x80) != 0;
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(
            length,
            (uint)(trimmed.Length + (needsPrefix ? 1 : 0)));
        stream.Write(length);
        if (needsPrefix)
        {
            stream.WriteByte(0);
        }

        stream.Write(trimmed);
    }

    /// <summary>把私钥文件 ACL 收紧为仅当前用户可读写。</summary>
    private static void RestrictPrivateKeyAcl(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var account = Environment.UserDomainName + "\\" + Environment.UserName;
            var startInfo = new ProcessStartInfo
            {
                FileName = "icacls.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add(path);
            startInfo.ArgumentList.Add("/inheritance:r");
            startInfo.ArgumentList.Add("/grant:r");
            startInfo.ArgumentList.Add(account + ":F");
            using var process = Process.Start(startInfo);
            process?.WaitForExit(5000);
        }
        catch
        {
            // ACL 收紧失败不阻塞首次使用，但用户在设置页可以看到密钥路径。
        }
    }
}
