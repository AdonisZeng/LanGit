namespace LanGit.Shared.Updates;

/// <summary>GitHub 更新源与发布资产命名约定。</summary>
public static class UpdateConstants
{
    /// <summary>GitHub 仓库所有者。</summary>
    public const string GitHubOwner = "AdonisZeng";

    /// <summary>GitHub 仓库名。</summary>
    public const string GitHubRepository = "LanGit";

    /// <summary>安装包资产前缀；完整文件名为 LanGit-Setup-&lt;版本&gt;.exe。</summary>
    public const string InstallerAssetPrefix = "LanGit-Setup-";

    /// <summary>SHA256 校验文件资产名。</summary>
    public const string ChecksumAssetName = "SHA256SUMS.txt";

    /// <summary>GitHub API 要求的 User-Agent。</summary>
    public const string UserAgent = "LanGit-Updater";

    /// <summary>GitHub REST API 版本。</summary>
    public const string GitHubApiVersion = "2022-11-28";

    /// <summary>检查更新的超时时间（秒）。</summary>
    public const int ApiTimeoutSeconds = 60;

    /// <summary>下载安装包的超时时间（分钟）。</summary>
    public const int DownloadTimeoutMinutes = 30;

    /// <summary>最新 Release API。</summary>
    public static string ReleasesApiUrl =>
        $"https://api.github.com/repos/{GitHubOwner}/{GitHubRepository}/releases/latest";

    /// <summary>Releases 页面，用于检查失败时给出手动入口。</summary>
    public static string ReleasesPageUrl =>
        $"https://github.com/{GitHubOwner}/{GitHubRepository}/releases";
}
