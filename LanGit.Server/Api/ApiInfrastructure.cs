using System.Text.Json;
using LanGit.Shared;
using Microsoft.AspNetCore.Http;

namespace LanGit.Server.Api;

/// <summary>
/// 统一的 ProblemDetails 输出。所有 API 错误都带稳定 code 字段，客户端据此分支。
/// </summary>
public static class ApiResponseWriter
{
    /// <summary>写入 problem+json 响应；响应已开始时静默跳过。</summary>
    public static async Task WriteProblemAsync(
        HttpContext context,
        int statusCode,
        string code,
        string message)
    {
        if (context.Response.HasStarted)
        {
            return;
        }

        context.Response.Clear();
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/problem+json; charset=utf-8";
        var payload = new Dictionary<string, object?>
        {
            ["type"] = "about:blank",
            ["title"] = message,
            ["status"] = statusCode,
            ["code"] = code,
        };
        await JsonSerializer.SerializeAsync(
                context.Response.Body,
                payload,
                JsonSerializerOptions.Web,
                context.RequestAborted)
            .ConfigureAwait(false);
    }
}

/// <summary>
/// 全请求客户端版本门槛。客户端每个请求都携带 X-LanGit-Client-Version，
/// 避免只校验登录、旧 Token 在服务端提高最低版本后仍可继续使用。
/// </summary>
public sealed class ClientVersionMiddleware
{
    private readonly RequestDelegate _next;

    /// <summary>创建版本校验中间件。</summary>
    public ClientVersionMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    /// <summary>校验客户端版本请求头。</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        var header = context.Request.Headers["X-LanGit-Client-Version"].ToString();
        if (!string.IsNullOrWhiteSpace(header))
        {
            var normalized = header.Split('-')[0].Trim();
            if (Version.TryParse(normalized, out var client)
                && Version.TryParse(LanGitConstants.MinClientVersion, out var minimum)
                && client < minimum)
            {
                await ApiResponseWriter.WriteProblemAsync(
                        context,
                        400,
                        ApiErrorCodes.ClientVersionTooLow,
                        $"客户端版本过低，请升级到 {LanGitConstants.MinClientVersion} 或更高版本。")
                    .ConfigureAwait(false);
                return;
            }
        }

        await _next(context).ConfigureAwait(false);
    }
}

/// <summary>
/// 业务异常与未处理异常的统一转换中间件。
/// 未处理异常只暴露追踪号，详细堆栈写服务端日志。
/// </summary>
public sealed class ApiExceptionMiddleware
{
    private readonly RequestDelegate _next;
    private readonly Infrastructure.FileLogger _logger;

    /// <summary>创建中间件。</summary>
    public ApiExceptionMiddleware(RequestDelegate next, Infrastructure.FileLogger logger)
    {
        _next = next;
        _logger = logger;
    }

    /// <summary>执行请求并转换异常。</summary>
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await _next(context).ConfigureAwait(false);
        }
        catch (ApiException ex)
        {
            await ApiResponseWriter.WriteProblemAsync(context, ex.StatusCode, ex.Code, ex.Message)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // 客户端主动断开，不写日志噪音。
        }
        catch (Exception ex)
        {
            var traceId = context.TraceIdentifier;
            _logger.Error($"未处理异常 {traceId} {context.Request.Method} {context.Request.Path}：{ex}");
            await ApiResponseWriter.WriteProblemAsync(
                    context,
                    500,
                    Shared.ApiErrorCodes.InternalError,
                    $"服务器内部错误，追踪号：{traceId}")
                .ConfigureAwait(false);
        }
    }
}

/// <summary>
/// 每次请求重新校验用户启用状态与 TokenVersion，并执行强制改密拦截。
/// </summary>
public sealed class UserStateMiddleware
{
    private readonly RequestDelegate _next;

    /// <summary>创建中间件。</summary>
    public UserStateMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    /// <summary>执行状态校验。</summary>
    public async Task InvokeAsync(HttpContext context, Services.CurrentUserService current)
    {
        if (context.User.Identity?.IsAuthenticated == true)
        {
            var (user, errorCode) = await current.TryLoadAsync().ConfigureAwait(false);
            if (user is null)
            {
                await ApiResponseWriter.WriteProblemAsync(
                        context,
                        401,
                        errorCode ?? Shared.ApiErrorCodes.AuthTokenExpired,
                        "登录已失效，请重新登录。")
                    .ConfigureAwait(false);
                return;
            }

            if (user.MustChangePassword && !IsPasswordChangePath(context.Request))
            {
                await ApiResponseWriter.WriteProblemAsync(
                        context,
                        403,
                        Shared.ApiErrorCodes.UserMustChangePassword,
                        "请先修改临时密码。")
                    .ConfigureAwait(false);
                return;
            }
        }

        await _next(context).ConfigureAwait(false);
    }

    /// <summary>强制改密期间仍允许访问的接口。</summary>
    private static bool IsPasswordChangePath(HttpRequest request)
    {
        var path = request.Path.Value ?? string.Empty;
        if (request.Method == HttpMethods.Get
            && path.Equals("/api/auth/me", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return request.Method == HttpMethods.Post
               && path.Equals("/api/auth/password", StringComparison.OrdinalIgnoreCase);
    }
}
