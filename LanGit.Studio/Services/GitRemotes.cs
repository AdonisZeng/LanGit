using System.Text.RegularExpressions;
using LanGit.Shared;
using LibGit2Sharp;

namespace LanGit.Studio.Services;

/// <summary>本地仓库配置的一个远端。</summary>
public sealed record RemoteInfo(string Name, string Url);

/// <summary>
/// GitHub 远端解析结果。Slug 为 owner/repo，WebUrl 为可直接在浏览器打开的仓库主页。
/// </summary>
public sealed record GitHubRemote(string RemoteName, string Url, string Slug, string WebUrl);

/// <summary>
/// 远端地址的识别与比较。只做纯解析，不访问网络。
/// 客户端靠它判断当前仓库属于 GitHub 还是局域网服务端，从而决定按钮与推送行为。
/// </summary>
public static partial class GitRemotes
{
    /// <summary>读取全部远端（名称与 URL）。</summary>
    public static IReadOnlyList<RemoteInfo> GetAll(string repositoryPath)
    {
        using var repo = new Repository(repositoryPath);
        return repo.Network.Remotes
            .Select(remote => new RemoteInfo(remote.Name, remote.Url))
            .ToList();
    }

    /// <summary>在远端集合中找出 GitHub 远端；origin 优先，其次按名称排序取第一个。</summary>
    public static GitHubRemote? FindGitHub(IReadOnlyList<RemoteInfo> remotes)
    {
        foreach (var remote in OrderByPreference(remotes))
        {
            if (TryParseGitHub(remote, out var github))
            {
                return github;
            }
        }

        return null;
    }

    /// <summary>读取并解析 GitHub 远端；没有时返回 null。</summary>
    public static GitHubRemote? FindGitHub(string repositoryPath)
    {
        return FindGitHub(GetAll(repositoryPath));
    }

    /// <summary>把单个远端解析为 GitHub 仓库；不是 github.com 时返回 false。</summary>
    public static bool TryParseGitHub(RemoteInfo remote, out GitHubRemote? result)
    {
        result = null;
        if (!TryParseUrl(remote.Url, out var host, out var path))
        {
            return false;
        }

        if (!host.Equals(LanGitConstants.GitHubHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 2)
        {
            return false;
        }

        var owner = segments[0];
        var name = segments[1];
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }

        if (owner.Length == 0 || name.Length == 0)
        {
            return false;
        }

        var slug = owner + "/" + name;
        result = new GitHubRemote(
            remote.Name,
            remote.Url,
            slug,
            "https://" + LanGitConstants.GitHubHost + "/" + slug);
        return true;
    }

    /// <summary>
    /// 判断远端是否指向本局域网服务端。主机名与端口都要一致，
    /// 因为同一台机器上的 SSH 端口可能与默认 22 不同。
    /// </summary>
    public static bool IsServerRemote(RemoteInfo remote, string serverHost, int serverPort)
    {
        if (!TryParseUrl(remote.Url, out var host, out var path)
            || !host.Equals(serverHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // github.com 永远不是本局域网服务端；即使服务器地址恰好同名也不能误判。
        if (host.Equals(LanGitConstants.GitHubHost, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var port = TryGetPort(remote.Url, out var parsedPort) ? parsedPort : LanGitConstants.DefaultSshPort;
        if (port != serverPort)
        {
            return false;
        }

        // 服务端仓库路径固定为 /<仓库名>.git。
        return path.EndsWith(".git", StringComparison.OrdinalIgnoreCase) && path.Count(c => c == '/') <= 1;
    }

    /// <summary>找出指向本服务端的远端；没有时返回 null。</summary>
    public static RemoteInfo? FindServerRemote(IReadOnlyList<RemoteInfo> remotes, string serverHost, int serverPort)
    {
        foreach (var remote in OrderByPreference(remotes))
        {
            if (IsServerRemote(remote, serverHost, serverPort))
            {
                return remote;
            }
        }

        return null;
    }

    /// <summary>
    /// 选出当前分支同步用的远端：优先分支跟踪的远端，其次 origin，最后第一个远端。
    /// 没有远端时返回 null。
    /// </summary>
    public static RemoteInfo? ResolveSyncRemote(IReadOnlyList<RemoteInfo> remotes, string? trackedRemoteName)
    {
        if (remotes.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(trackedRemoteName))
        {
            var tracked = remotes.FirstOrDefault(
                r => string.Equals(r.Name, trackedRemoteName, StringComparison.OrdinalIgnoreCase));
            if (tracked is not null)
            {
                return tracked;
            }
        }

        return OrderByPreference(remotes).First();
    }

    /// <summary>把 scp 形式（git@host:path）与标准 URL 统一解析为主机名与路径。</summary>
    public static bool TryParseUrl(string? url, out string host, out string path)
    {
        host = string.Empty;
        path = string.Empty;

        var text = (url ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            return false;
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            var scp = ScpRegex().Match(text);
            if (scp.Success)
            {
                host = scp.Groups["host"].Value;
                path = scp.Groups["path"].Value.Trim('/');
                return host.Length > 0 && path.Length > 0;
            }
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            return false;
        }

        host = uri.Host;
        path = uri.AbsolutePath.Trim('/');
        return host.Length > 0;
    }

    /// <summary>取远端 URL 中显式声明的端口；未声明时返回 false。</summary>
    private static bool TryGetPort(string url, out int port)
    {
        port = 0;
        var text = (url ?? string.Empty).Trim();
        if (!text.Contains("://", StringComparison.Ordinal))
        {
            // scp 形式不能带端口，按默认端口处理。
            return false;
        }

        return Uri.TryCreate(text, UriKind.Absolute, out var uri)
               && !uri.IsDefaultPort
               && int.TryParse(uri.Port.ToString(), out port);
    }

    private static IEnumerable<RemoteInfo> OrderByPreference(IReadOnlyList<RemoteInfo> remotes)
    {
        return remotes
            .OrderBy(r => string.Equals(r.Name, "origin", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>匹配 user@host:path 形式；用于 git@github.com:owner/repo.git。</summary>
    [GeneratedRegex("^(?<user>[^@/\\s]+)@(?<host>[^:/\\s]+):(?<path>.+)$", RegexOptions.CultureInvariant)]
    private static partial Regex ScpRegex();
}
