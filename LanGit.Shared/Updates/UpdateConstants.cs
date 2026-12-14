namespace LanGit.Shared.Updates;

/// <summary>GitHub 更新源与发布资产命名约定。</summary>
public static class UpdateConstants
{
    /// <summary>GitHub 仓库所有者。</summary>
    public const string GitHubOwner = "AdonisZeng";

    /// <summary>GitHub 仓库名。</summary>
    public const string GitHubRepository = "LanGit";

    /// <summary>服务器端安装包资产前缀；完整文件名为 LanGit-Server-Setup-&lt;版本&gt;.exe。</summary>
    public const string ServerInstallerAssetPrefix = "LanGit-Server-Setup-";

    /// <summary>客户端安装包资产前缀；完整文件名为 LanGit-Client-Setup-&lt;版本&gt;.exe。</summary>
    public const string ClientInstallerAssetPrefix = "LanGit-Client-Setup-";

    /// <summary>
    /// 旧版整合安装包前缀（LanGit-Setup-&lt;版本&gt;.exe，服务器端与客户端合一）。
    /// 仅用于兼容旧 Release；新发布必须提供按组件拆分的两个安装包。
    /// </summary>
    public const string LegacyInstallerAssetPrefix = "LanGit-Setup-";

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

    /// <summary>某个组件对应的安装包资产前缀。</summary>
    public static string InstallerPrefix(UpdateTarget target) =>
        target == UpdateTarget.Server ? ServerInstallerAssetPrefix : ClientInstallerAssetPrefix;

    /// <summary>某个组件安装包的完整资产名。</summary>
    public static string InstallerAssetName(UpdateTarget target, string version) =>
        InstallerPrefix(target) + version + ".exe";
}
