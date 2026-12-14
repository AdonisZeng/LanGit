using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LanGit.Shared.Updates;

/// <summary>
/// 基于 GitHub Releases 的更新检查与安装包下载。
/// 只依赖公开的 Releases API；私有仓库的 Release 资产匿名不可下载。
/// </summary>
public static class GitHubUpdateService
{
    private static readonly HttpClient Http = CreateHttpClient();

    /// <summary>
    /// 查询最新稳定 Release，并与当前程序版本比较。
    /// 安装包按组件拆分，target 决定选用哪个资产（服务器端 / 客户端）。
    /// </summary>
    public static async Task<UpdateCheckResult> CheckAsync(
        UpdateTarget target,
        CancellationToken cancellationToken = default)
    {
        using var timeout = CreateLinkedTimeout(
            cancellationToken,
            TimeSpan.FromSeconds(UpdateConstants.ApiTimeoutSeconds));
        using var request = new HttpRequestMessage(HttpMethod.Get, UpdateConstants.ReleasesApiUrl);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

        try
        {
            using var response = await Http.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                throw new UpdateException(
                    "未找到最新 Release；如果仓库是私有的，请改为公开仓库或使用内部文件服务器分发。");
            }

            if (response.StatusCode == HttpStatusCode.Forbidden && IsRateLimited(response))
            {
                throw new UpdateException("GitHub API 请求次数已用尽，请稍后再试。");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new UpdateException(
                    $"GitHub 返回 HTTP {(int)response.StatusCode}，无法检查更新。");
            }

            var release = await response.Content
                .ReadFromJsonAsync<GitHubRelease>(timeout.Token)
                .ConfigureAwait(false);
            return BuildResult(
                release ?? throw new UpdateException("GitHub 返回了空的 Release 数据。"),
                target);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UpdateException("连接 GitHub 超时，请检查网络或代理设置。");
        }
        catch (HttpRequestException ex)
        {
            throw new UpdateException("无法连接 GitHub，请检查网络或代理设置。", ex);
        }
        catch (JsonException ex)
        {
            throw new UpdateException("GitHub 返回的 Release 数据无法解析。", ex);
        }
    }

    /// <summary>
    /// 下载并校验安装包。校验通过后返回临时文件路径；
    /// 任何失败都会删除不完整文件，避免把损坏的 exe 交给用户。
    /// </summary>
    public static async Task<string> DownloadInstallerAsync(
        UpdateCheckResult update,
        IProgress<UpdateProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!update.CanInstall)
        {
            throw new UpdateException("当前 Release 缺少安装包或校验文件，无法自动安装。");
        }

        var installerName = Path.GetFileName(update.InstallerAssetName!);
        // 允许当前组件的包名，也允许旧版整合包名（升级路径不断）。
        if ((!installerName.StartsWith(
                 UpdateConstants.InstallerPrefix(update.Target), StringComparison.OrdinalIgnoreCase)
             && !installerName.StartsWith(
                 UpdateConstants.LegacyInstallerAssetPrefix, StringComparison.OrdinalIgnoreCase))
            || !installerName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new UpdateException("Release 中的安装包文件名不符合约定。");
        }

        // 每个版本使用独立目录，避免旧安装包被误用；目录最终由系统临时目录回收。
        var directory = Path.Combine(
            Path.GetTempPath(),
            "LanGit",
            "Updates",
            update.LatestVersion.ToString());
        Directory.CreateDirectory(directory);
        var targetPath = Path.Combine(directory, installerName);

        using var timeout = CreateLinkedTimeout(
            cancellationToken,
            TimeSpan.FromMinutes(UpdateConstants.DownloadTimeoutMinutes));
        try
        {
            var expectedHash = await DownloadChecksumAsync(
                    update.ChecksumDownloadUrl!,
                    installerName,
                    timeout.Token)
                .ConfigureAwait(false);
            var actualHash = await DownloadFileAsync(
                    update.InstallerDownloadUrl!,
                    targetPath,
                    update.InstallerSize,
                    progress,
                    timeout.Token)
                .ConfigureAwait(false);
            if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(targetPath);
                throw new UpdateException("安装包 SHA256 校验失败，已删除下载文件。");
            }

            return targetPath;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryDelete(targetPath);
            throw new UpdateException("下载安装包超时，请稍后重试。");
        }
        catch
        {
            TryDelete(targetPath);
            throw;
        }
    }

    /// <summary>
    /// 启动 Inno Setup 安装程序。
    /// 新安装包本身就是单组件包，不再有组件选择页，<c>/COMPONENTS</c> 会被忽略；
    /// 该参数只为兼容旧版整合安装包（内含 server/client 两个组件，需要预选）。
    /// 调用方应在成功后退出当前进程，让安装程序替换文件并重新启动。
    /// </summary>
    public static void LaunchInstaller(string installerPath, UpdateTarget target)
    {
        if (!File.Exists(installerPath))
        {
            throw new UpdateException("安装包不存在，请重新下载。");
        }

        var component = target == UpdateTarget.Server ? "server" : "client";
        var arguments = $"/COMPONENTS=\"{component}\" /CLOSEAPPLICATIONS /NORESTART";
        try
        {
            var process = Process.Start(new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = arguments,
                UseShellExecute = true,
                WorkingDirectory = Path.GetDirectoryName(installerPath) ?? string.Empty,
            });
            if (process is null)
            {
                throw new UpdateException("无法启动安装程序。");
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            // 1223 = ERROR_CANCELLED，用户拒绝了 UAC 提权。
            throw new UpdateException("已取消安装程序的权限请求。", ex);
        }
        catch (Exception ex) when (ex is not UpdateException)
        {
            throw new UpdateException("启动安装程序失败：" + ex.Message, ex);
        }
    }

    private static UpdateCheckResult BuildResult(GitHubRelease release, UpdateTarget target)
    {
        if (release.PreRelease || release.Draft)
        {
            throw new UpdateException("最新 Release 是预发布版本，已跳过；请发布正式版并设为 latest。");
        }

        if (string.IsNullOrWhiteSpace(release.TagName)
            || !SemanticVersion.TryParse(release.TagName, out var latestVersion))
        {
            throw new UpdateException($"最新 Release 的 tag 不是合法版本号：{release.TagName}");
        }

        var currentVersion = AppVersion.Parsed;
        var assets = release.Assets ?? Array.Empty<GitHubAsset>();
        var checksum = assets.FirstOrDefault(
            x => string.Equals(
                x.Name,
                UpdateConstants.ChecksumAssetName,
                StringComparison.OrdinalIgnoreCase));

        var installer = SelectInstaller(assets, target, latestVersion);

        var installerUrl = string.IsNullOrWhiteSpace(installer?.BrowserDownloadUrl)
            ? null
            : installer.BrowserDownloadUrl;
        var checksumUrl = string.IsNullOrWhiteSpace(checksum?.BrowserDownloadUrl)
            ? null
            : checksum.BrowserDownloadUrl;

        if (latestVersion > currentVersion
            && (installer is null || installerUrl is null || checksum is null || checksumUrl is null))
        {
            throw new UpdateException(
                $"最新 Release 缺少 {UpdateConstants.InstallerAssetName(target, "<版本>")}"
                + " 或 SHA256SUMS.txt，无法自动更新。");
        }

        return new UpdateCheckResult(
            currentVersion,
            latestVersion,
            release.TagName,
            string.IsNullOrWhiteSpace(release.Name) ? release.TagName : release.Name,
            release.Body ?? string.Empty,
            string.IsNullOrWhiteSpace(release.HtmlUrl)
                ? UpdateConstants.ReleasesPageUrl
                : release.HtmlUrl,
            target,
            installer?.Name,
            installerUrl,
            installer?.Size ?? 0,
            checksumUrl);
    }

    /// <summary>
    /// 在 Release 资产里挑选当前组件对应的安装包。
    /// 优先精确匹配 <c>LanGit-{Server|Client}-Setup-&lt;版本&gt;.exe</c>；
    /// 其次接受同组件的其他版本号命名（旧客户端按资产名兜底）；
    /// 最后才回退到旧版整合安装包 <c>LanGit-Setup-&lt;版本&gt;.exe</c>。
    /// 旧包同时含客户端与服务器端，体积大但能保证升级路径不断。
    /// </summary>
    private static GitHubAsset? SelectInstaller(
        GitHubAsset[] assets,
        UpdateTarget target,
        SemanticVersion latestVersion)
    {
        var exeAssets = assets
            .Where(x => x.Name is not null
                        && x.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var prefix = UpdateConstants.InstallerPrefix(target);
        var expectedName = UpdateConstants.InstallerAssetName(target, latestVersion.ToString());

        return exeAssets.FirstOrDefault(
                   x => string.Equals(x.Name, expectedName, StringComparison.OrdinalIgnoreCase))
               ?? exeAssets.FirstOrDefault(
                   x => x.Name!.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
               ?? exeAssets.FirstOrDefault(
                   x => x.Name!.StartsWith(
                       UpdateConstants.LegacyInstallerAssetPrefix,
                       StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<string> DownloadChecksumAsync(
        string url,
        string installerName,
        CancellationToken cancellationToken)
    {
        string text;
        try
        {
            text = await Http.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new UpdateException("下载 SHA256SUMS.txt 失败，请检查网络。", ex);
        }

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            // 兼容 sha256sum 的空格分隔与二进制模式星号前缀。
            var space = line.IndexOf(' ');
            if (space <= 0)
            {
                continue;
            }

            var hash = line[..space].Trim();
            var name = line[(space + 1)..].Trim().TrimStart('*');
            if (hash.Length == 64
                && hash.All(char.IsAsciiHexDigit)
                && string.Equals(name, installerName, StringComparison.OrdinalIgnoreCase))
            {
                return hash;
            }
        }

        throw new UpdateException($"SHA256SUMS.txt 中未找到 {installerName} 的校验值。");
    }

    private static async Task<string> DownloadFileAsync(
        string url,
        string targetPath,
        long expectedSize,
        IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            using var response = await Http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new UpdateException(
                    $"下载安装包失败（HTTP {(int)response.StatusCode}）。");
            }

            var total = response.Content.Headers.ContentLength;
            if ((total is null or <= 0) && expectedSize > 0)
            {
                total = expectedSize;
            }

            await using var source = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);
            await using var target = new FileStream(
                targetPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long received = 0;
            progress?.Report(new UpdateProgress(0, total));

            while (true)
            {
                var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await target
                    .WriteAsync(buffer.AsMemory(0, read), cancellationToken)
                    .ConfigureAwait(false);
                hash.AppendData(buffer, 0, read);
                received += read;
                progress?.Report(new UpdateProgress(received, total));
            }

            await target.FlushAsync(cancellationToken).ConfigureAwait(false);
            return Convert.ToHexString(hash.GetHashAndReset());
        }
        catch (HttpRequestException ex)
        {
            throw new UpdateException("下载安装包失败，请检查网络。", ex);
        }
    }

    private static HttpClient CreateHttpClient()
    {
        // 下载大安装包可能持续数分钟，超时由每次调用的 CTS 控制，而不是 HttpClient。
        var client = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        client.DefaultRequestHeaders.UserAgent.ParseAdd(UpdateConstants.UserAgent);
        client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", UpdateConstants.GitHubApiVersion);
        return client;
    }

    private static CancellationTokenSource CreateLinkedTimeout(
        CancellationToken cancellationToken,
        TimeSpan timeout)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        source.CancelAfter(timeout);
        return source;
    }

    private static bool IsRateLimited(HttpResponseMessage response)
    {
        return response.Headers.TryGetValues("X-RateLimit-Remaining", out var values)
               && string.Equals(values.FirstOrDefault(), "0", StringComparison.Ordinal);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // 临时文件清理失败不影响更新流程，系统会回收临时目录。
        }
    }

    private sealed record GitHubRelease(
        [property: JsonPropertyName("tag_name")] string? TagName,
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("body")] string? Body,
        [property: JsonPropertyName("html_url")] string? HtmlUrl,
        [property: JsonPropertyName("prerelease")] bool PreRelease,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("assets")] GitHubAsset[]? Assets);

    private sealed record GitHubAsset(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("browser_download_url")] string? BrowserDownloadUrl,
        [property: JsonPropertyName("size")] long Size);
}
