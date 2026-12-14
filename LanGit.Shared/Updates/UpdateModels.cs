namespace LanGit.Shared.Updates;

/// <summary>
/// 一次更新检查的结果。
/// 安装包按组件拆分：服务器端与客户端各一个资产，只下载自己需要的那个。
/// </summary>
public sealed record UpdateCheckResult(
    SemanticVersion CurrentVersion,
    SemanticVersion LatestVersion,
    string TagName,
    string ReleaseName,
    string ReleaseNotes,
    string ReleasePageUrl,
    UpdateTarget Target,
    string? InstallerAssetName,
    string? InstallerDownloadUrl,
    long InstallerSize,
    string? ChecksumDownloadUrl)
{
    /// <summary>最新版本是否高于当前版本。</summary>
    public bool IsUpdateAvailable => LatestVersion > CurrentVersion;

    /// <summary>是否具备自动下载安装所需的全部资产。</summary>
    public bool CanInstall => IsUpdateAvailable
                              && !string.IsNullOrWhiteSpace(InstallerAssetName)
                              && !string.IsNullOrWhiteSpace(InstallerDownloadUrl)
                              && !string.IsNullOrWhiteSpace(ChecksumDownloadUrl);
}

/// <summary>安装包下载进度。</summary>
public readonly record struct UpdateProgress(long ReceivedBytes, long? TotalBytes)
{
    /// <summary>百分比；总长度未知时为 null。</summary>
    public double? Percent => TotalBytes is > 0
        ? Math.Clamp(ReceivedBytes * 100d / TotalBytes.Value, 0d, 100d)
        : null;
}

/// <summary>安装目标，决定下载哪个安装包、传给 Inno Setup 的组件名。</summary>
public enum UpdateTarget
{
    /// <summary>客户端（Studio）。</summary>
    Client,

    /// <summary>服务器端（Server + Agent）。</summary>
    Server,
}

/// <summary>更新过程中可展示给用户的异常。</summary>
public sealed class UpdateException : Exception
{
    /// <summary>创建更新异常。</summary>
    public UpdateException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
