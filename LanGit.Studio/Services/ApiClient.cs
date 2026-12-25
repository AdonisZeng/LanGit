using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using LanGit.Shared;
using LanGit.Shared.Diagnostics;
using LanGit.Shared.Updates;

namespace LanGit.Studio.Services;

/// <summary>API 业务异常，携带 HTTP 状态码与稳定错误码。</summary>
public sealed class ApiClientException : Exception
{
    /// <summary>创建异常。</summary>
    public ApiClientException(int statusCode, string code, string message)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    /// <summary>HTTP 状态码。</summary>
    public int StatusCode { get; }

    /// <summary>服务端错误码。</summary>
    public string Code { get; }
}

/// <summary>
/// Studio 的 REST 客户端。只负责契约调用与错误解析，不处理界面状态。
/// </summary>
public sealed class ApiClient : IDisposable
{
    private readonly HttpClient _http;

    /// <summary>按服务器地址创建客户端；地址会被规范化。</summary>
    public ApiClient(string serverUrl)
    {
        ServerUrl = NormalizeServerUrl(serverUrl);
        _http = new HttpClient
        {
            BaseAddress = new Uri(ServerUrl + "/"),
            Timeout = TimeSpan.FromSeconds(30),
        };
        _http.DefaultRequestHeaders.Add("X-LanGit-Client-Version", AppVersion.Current);
    }

    /// <summary>规范化后的服务器地址。</summary>
    public string ServerUrl { get; }

    /// <summary>当前 JWT；为空表示匿名。</summary>
    public string? Token { get; set; }

    /// <summary>把“主机”或“主机:端口”补全为 http URL，默认端口 5100。</summary>
    public static string NormalizeServerUrl(string input)
    {
        var text = (input ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            throw new ArgumentException("服务器地址不能为空。");
        }

        if (!text.Contains("://", StringComparison.Ordinal))
        {
            text = "http://" + text;
        }

        var uri = new Uri(text);
        var builder = new UriBuilder(uri);
        if (uri.IsDefaultPort)
        {
            builder.Port = LanGitConstants.DefaultApiPort;
        }

        builder.Path = string.Empty;
        builder.Query = string.Empty;
        builder.Fragment = string.Empty;
        return builder.Uri.GetLeftPart(UriPartial.Authority);
    }

    /// <summary>登录。</summary>
    public async Task<LoginResponse> LoginAsync(
        string userName,
        string password,
        CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "api/auth/login")
        {
            Content = JsonContent.Create(new LoginRequest(userName, password, LanGitConstants.ServerVersion)),
        };
        var response = await SendAsync<LoginResponse>(request, cancellationToken).ConfigureAwait(false);
        Token = response.Token;
        return response;
    }

    /// <summary>获取当前用户信息。</summary>
    public Task<UserDto> GetMeAsync(CancellationToken cancellationToken = default)
    {
        return SendAsync<UserDto>(
            new HttpRequestMessage(HttpMethod.Get, "api/auth/me"),
            cancellationToken);
    }

    /// <summary>用当前有效 Token 续期，服务端返回新的会话 Token。</summary>
    public async Task<LoginResponse> RefreshAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendAsync<LoginResponse>(
                new HttpRequestMessage(HttpMethod.Post, "api/auth/refresh"),
                cancellationToken)
            .ConfigureAwait(false);
        Token = response.Token;
        return response;
    }

    /// <summary>修改密码，返回新 Token。</summary>
    public async Task<LoginResponse> ChangePasswordAsync(
        string currentPassword,
        string newPassword,
        CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "api/auth/password")
        {
            Content = JsonContent.Create(new ChangePasswordRequest(currentPassword, newPassword)),
        };
        var response = await SendAsync<LoginResponse>(request, cancellationToken).ConfigureAwait(false);
        Token = response.Token;
        return response;
    }

    /// <summary>获取自己的公钥列表。</summary>
    public Task<List<SshKeyDto>> GetKeysAsync(CancellationToken cancellationToken = default)
    {
        return SendAsync<List<SshKeyDto>>(
            new HttpRequestMessage(HttpMethod.Get, "api/me/keys"),
            cancellationToken);
    }

    /// <summary>上传公钥。</summary>
    public Task<SshKeyDto> AddKeyAsync(
        string title,
        string publicKey,
        CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "api/me/keys")
        {
            Content = JsonContent.Create(new AddSshKeyRequest(title, publicKey)),
        };
        return SendAsync<SshKeyDto>(request, cancellationToken);
    }

    /// <summary>获取可见仓库列表。</summary>
    public Task<List<RepositoryDto>> GetRepositoriesAsync(CancellationToken cancellationToken = default)
    {
        return SendAsync<List<RepositoryDto>>(
            new HttpRequestMessage(HttpMethod.Get, "api/repos"),
            cancellationToken);
    }

    /// <summary>
    /// 在服务端新建仓库。管理员可建任意仓库；开发者建仓用于把本地仓库发布上来，
    /// 服务端会把发起者设为该仓库的 Maintainer。
    /// </summary>
    public Task<RepositoryDto> CreateRepositoryAsync(
        CreateRepositoryRequest request,
        CancellationToken cancellationToken = default)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "api/repos")
        {
            Content = JsonContent.Create(request),
        };
        return SendAsync<RepositoryDto>(message, cancellationToken);
    }

    /// <summary>获取系统信息。</summary>
    public Task<SystemInfoDto> GetSystemInfoAsync(CancellationToken cancellationToken = default)
    {
        return SendAsync<SystemInfoDto>(
            new HttpRequestMessage(HttpMethod.Get, "api/system/info"),
            cancellationToken);
    }

    /// <summary>读取仓库成员列表（需要管理员权限）。</summary>
    public Task<List<RepoMemberDto>> GetMembersAsync(int repoId, CancellationToken cancellationToken = default)
    {
        return SendAsync<List<RepoMemberDto>>(
            new HttpRequestMessage(HttpMethod.Get, $"api/repos/{repoId}/members"),
            cancellationToken);
    }

    /// <summary>读取仓库保护分支（需要管理员权限）。</summary>
    public Task<List<ProtectedBranchDto>> GetProtectionAsync(int repoId, CancellationToken cancellationToken = default)
    {
        return SendAsync<List<ProtectedBranchDto>>(
            new HttpRequestMessage(HttpMethod.Get, $"api/repos/{repoId}/protection"),
            cancellationToken);
    }

    /// <summary>读取仓库详情。</summary>
    public Task<RepositoryDto> GetRepositoryAsync(int repoId, CancellationToken cancellationToken = default)
    {
        return SendAsync<RepositoryDto>(
            new HttpRequestMessage(HttpMethod.Get, $"api/repos/{repoId}"),
            cancellationToken);
    }

    /// <summary>分页查询审计（需要管理员权限）。</summary>
    public Task<PagedResult<AuditEntryDto>> GetAuditAsync(
        int page = 1,
        int pageSize = LanGitConstants.DefaultPageSize,
        int? repoId = null,
        string? result = null,
        CancellationToken cancellationToken = default)
    {
        var query = $"?page={page}&pageSize={pageSize}";
        if (repoId is int id)
        {
            query += "&repoId=" + id;
        }

        if (!string.IsNullOrWhiteSpace(result))
        {
            query += "&result=" + Uri.EscapeDataString(result);
        }

        return SendAsync<PagedResult<AuditEntryDto>>(
            new HttpRequestMessage(HttpMethod.Get, "api/audit" + query),
            cancellationToken);
    }

    /// <summary>服务器健康检查（需要管理员权限）。</summary>
    public Task<HealthDto> GetHealthAsync(CancellationToken cancellationToken = default)
    {
        return SendAsync<HealthDto>(
            new HttpRequestMessage(HttpMethod.Get, "api/system/health"),
            cancellationToken);
    }

    /// <summary>释放 HTTP 连接。</summary>
    public void Dispose()
    {
        _http.Dispose();
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(Token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        }

        // 只记录方法、路径与结果码；不记录 Authorization 头与请求体，避免 Token 落盘。
        var target = request.RequestUri?.ToString() ?? "?";
        AppLog.Debug("请求 " + request.Method + " " + target);
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Error("请求失败 " + request.Method + " " + target, ex);
            throw;
        }

        using var scope = response;
        if (!response.IsSuccessStatusCode)
        {
            AppLog.Warn("请求返回 " + (int)response.StatusCode + " " + request.Method + " " + target);
            await ThrowFromResponseAsync(response).ConfigureAwait(false);
        }

        AppLog.Debug("请求成功 " + (int)response.StatusCode + " " + request.Method + " " + target);

        var data = await response.Content
            .ReadFromJsonAsync<T>(cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        return data ?? throw new ApiClientException(
            (int)HttpStatusCode.BadGateway,
            ApiErrorCodes.InternalError,
            "服务器返回了空响应。");
    }

    private static async Task ThrowFromResponseAsync(HttpResponseMessage response)
    {
        var status = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        var code = ApiErrorCodes.InternalError;
        var message = $"请求失败（HTTP {status}）。";
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.TryGetProperty("code", out var codeValue))
            {
                code = codeValue.GetString() ?? code;
            }

            if (root.TryGetProperty("title", out var title))
            {
                message = title.GetString() ?? message;
            }
            else if (root.TryGetProperty("detail", out var detail))
            {
                message = detail.GetString() ?? message;
            }
        }
        catch (JsonException)
        {
            if (!string.IsNullOrWhiteSpace(body))
            {
                message = body;
            }
        }

        throw new ApiClientException(status, code, message);
    }
}
