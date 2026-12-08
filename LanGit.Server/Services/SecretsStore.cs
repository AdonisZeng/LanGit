using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LanGit.Core.Paths;
using LanGit.Server.Infrastructure;

namespace LanGit.Server.Services;

/// <summary>
/// secrets.dat 的明文结构。使用规范化登录名作为密码哈希键，
/// 避免用户 ID 变化或改名造成迁移问题。
/// </summary>
public sealed class SecretsDocument
{
    /// <summary>JWT 签名密钥（base64，32 字节）。</summary>
    public string JwtKey { get; set; } = string.Empty;

    /// <summary>规范化登录名到密码哈希的映射。</summary>
    public Dictionary<string, string> PasswordHashes { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// DPAPI LocalMachine 加密的凭据存储。
/// 所有读写串行化，写入采用临时文件 + 原子替换，避免半写损坏。
/// </summary>
public sealed class SecretsStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LanGit.Secrets.v1");

    private readonly string _path;
    private readonly FileLogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly JsonSerializerOptions _jsonOptions = new(LanJson.Options)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private SecretsDocument _document = new();

    /// <summary>创建凭据存储。</summary>
    public SecretsStore(string path, FileLogger logger)
    {
        _path = path;
        _logger = logger;
    }

    /// <summary>
    /// 凭据文件损坏时的提示。非空表示管理员需要重置密码或重新生成 JWT 密钥。
    /// </summary>
    public string? ResetNotice { get; private set; }

    /// <summary>加载或创建凭据文件。</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path))
            {
                _document = CreateDocument();
                await SaveLockedAsync(cancellationToken).ConfigureAwait(false);
                return;
            }

            try
            {
                var encrypted = await File.ReadAllBytesAsync(_path, cancellationToken).ConfigureAwait(false);
                var plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.LocalMachine);
                var document = JsonSerializer.Deserialize<SecretsDocument>(plain, _jsonOptions);
                if (document is null || string.IsNullOrWhiteSpace(document.JwtKey))
                {
                    throw new InvalidOperationException("凭据文件内容不完整。");
                }

                _document = document;
                NormalizeKeys();
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException or InvalidOperationException)
            {
                // 损坏文件先备份，再生成新密钥；密码哈希丢失后需要通过界面重置。
                ResetNotice = "凭据文件无法解密，已重新生成 JWT 密钥。请重置管理员密码。";
                _logger.Error("secrets.dat 无法读取：" + ex.Message);
                TryBackupCorruptFile();
                _document = CreateDocument();
                await SaveLockedAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>获取 JWT 密钥字节。</summary>
    public byte[] GetJwtKeyBytes()
    {
        return Convert.FromBase64String(_document.JwtKey);
    }

    /// <summary>尝试读取指定登录名的密码哈希。</summary>
    public bool TryGetPasswordHash(string userName, out string hash)
    {
        return _document.PasswordHashes.TryGetValue(NormalizeUserName(userName), out hash!);
    }

    /// <summary>写入或替换密码哈希并落盘。</summary>
    public async Task SetPasswordHashAsync(
        string userName,
        string passwordHash,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _document.PasswordHashes[NormalizeUserName(userName)] = passwordHash;
            await SaveLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>删除指定登录名的密码哈希并落盘。</summary>
    public async Task RemovePasswordHashAsync(string userName, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_document.PasswordHashes.Remove(NormalizeUserName(userName)))
            {
                await SaveLockedAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>重新生成 JWT 密钥，使所有已签发 Token 失效。</summary>
    public async Task RegenerateJwtKeyAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _document.JwtKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
            await SaveLockedAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>规范化登录名：去空白、转小写。</summary>
    public static string NormalizeUserName(string userName)
    {
        return userName.Trim().ToLowerInvariant();
    }

    private SecretsDocument CreateDocument()
    {
        return new SecretsDocument
        {
            JwtKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            PasswordHashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        };
    }

    private void NormalizeKeys()
    {
        if (_document.PasswordHashes.Comparer == StringComparer.OrdinalIgnoreCase)
        {
            return;
        }

        var normalized = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in _document.PasswordHashes)
        {
            normalized[NormalizeUserName(pair.Key)] = pair.Value;
        }

        _document.PasswordHashes = normalized;
    }

    private async Task SaveLockedAsync(CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var json = JsonSerializer.SerializeToUtf8Bytes(_document, _jsonOptions);
        var encrypted = ProtectedData.Protect(json, Entropy, DataProtectionScope.LocalMachine);
        var temp = _path + ".tmp";
        await File.WriteAllBytesAsync(temp, encrypted, cancellationToken).ConfigureAwait(false);
        File.Move(temp, _path, overwrite: true);
        RestrictFileAcl(_path);
    }

    private void TryBackupCorruptFile()
    {
        try
        {
            var backup = _path + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss");
            File.Move(_path, backup, overwrite: true);
        }
        catch (Exception ex)
        {
            _logger.Warn("备份损坏的 secrets.dat 失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 用 SID 设置 ACL，避免受系统语言影响。失败仅记录日志，
    /// 首次配置向导会再次统一收紧目录 ACL。
    /// </summary>
    private void RestrictFileAcl(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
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
            startInfo.ArgumentList.Add("*S-1-5-32-544:F");
            startInfo.ArgumentList.Add("*S-1-5-18:F");
            using var process = Process.Start(startInfo);
            process?.WaitForExit(5000);
        }
        catch (Exception ex)
        {
            _logger.Warn("设置 secrets.dat ACL 失败：" + ex.Message);
        }
    }
}
