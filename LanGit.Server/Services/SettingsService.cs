using System.Text.Json;
using LanGit.Core.Paths;
using LanGit.Server.Infrastructure;

namespace LanGit.Server.Services;

/// <summary>
/// 服务端配置与凭据的统一入口。
/// config.json 只存非敏感配置；secrets.dat 由 <see cref="SecretsStore"/> 单独管理。
/// </summary>
public sealed class SettingsService
{
    /// <summary>创建配置服务并立即构造日志器。</summary>
    public SettingsService(LanPaths paths)
    {
        Paths = paths;
        Logger = new FileLogger(paths.LogsDir);
        Secrets = new SecretsStore(paths.SecretsPath, Logger);
    }

    /// <summary>路径布局。</summary>
    public LanPaths Paths { get; }

    /// <summary>非敏感配置。</summary>
    public LanServerConfig Config { get; private set; } = new();

    /// <summary>凭据存储。</summary>
    public SecretsStore Secrets { get; }

    /// <summary>服务端文件日志。</summary>
    public FileLogger Logger { get; }

    /// <summary>是否已完成首次配置。</summary>
    public bool IsConfigured => Config.Configured;

    /// <summary>凭据重置提示。</summary>
    public string? SecurityNotice => Secrets.ResetNotice;

    /// <summary>加载配置与凭据；配置文件损坏时回退默认配置并要求重新配置。</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        Config = await LoadConfigAsync(cancellationToken).ConfigureAwait(false);
        NormalizeConfig();

        // 仓库根目录必须在 EnsureDirectories 之前生效，否则启动时仍会去创建默认的 repos 目录。
        Paths.SetReposRoot(Config.ReposRoot, Config.LegacyReposRoots);
        Paths.EnsureDirectories();
        await Secrets.LoadAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>保存非敏感配置，采用临时文件 + 原子替换。</summary>
    public async Task SaveConfigAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Paths.ConfigDir);
        var json = JsonSerializer.Serialize(Config, LanJson.Options);
        var temp = Paths.ConfigPath + ".tmp";
        await File.WriteAllTextAsync(temp, json, cancellationToken).ConfigureAwait(false);
        File.Move(temp, Paths.ConfigPath, overwrite: true);
    }

    /// <summary>解析 git.exe 路径；未探测到返回空字符串。</summary>
    public string ResolveGitPath()
    {
        return GitLocator.Find(Config.GitPath) ?? string.Empty;
    }

    private async Task<LanServerConfig> LoadConfigAsync(CancellationToken cancellationToken)
    {
        if (!File.Exists(Paths.ConfigPath))
        {
            return new LanServerConfig();
        }

        try
        {
            var json = await File.ReadAllTextAsync(Paths.ConfigPath, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<LanServerConfig>(json, LanJson.Options)
                   ?? new LanServerConfig();
        }
        catch (Exception ex)
        {
            Logger.Error("读取 config.json 失败，已回退默认配置：" + ex.Message);
            return new LanServerConfig();
        }
    }

    private void NormalizeConfig()
    {
        if (Config.ApiPort is < 1 or > 65535)
        {
            Config.ApiPort = Shared.LanGitConstants.DefaultApiPort;
        }

        if (Config.SshPort is < 1 or > 65535)
        {
            Config.SshPort = Shared.LanGitConstants.DefaultSshPort;
        }

        if (string.IsNullOrWhiteSpace(Config.ApiBindAddress))
        {
            Config.ApiBindAddress = "0.0.0.0";
        }

        if (string.IsNullOrWhiteSpace(Config.SshUser))
        {
            Config.SshUser = Shared.LanGitConstants.DefaultSshUser;
        }
    }
}
