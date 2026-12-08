namespace LanGit.Server.Api;

/// <summary>
/// 业务异常。携带稳定错误码，由 API 中间件转换为 ProblemDetails。
/// </summary>
public sealed class ApiException : Exception
{
    /// <summary>创建业务异常。</summary>
    public ApiException(int statusCode, string code, string message)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    /// <summary>HTTP 状态码。</summary>
    public int StatusCode { get; }

    /// <summary>稳定错误码。</summary>
    public string Code { get; }

    /// <summary>构造 400 参数校验错误。</summary>
    public static ApiException Validation(string message)
    {
        return new ApiException(400, Shared.ApiErrorCodes.ValidationFailed, message);
    }

    /// <summary>构造 404 错误。</summary>
    public static ApiException NotFound(string code, string message)
    {
        return new ApiException(404, code, message);
    }

    /// <summary>构造 403 错误。</summary>
    public static ApiException Forbidden(string code, string message)
    {
        return new ApiException(403, code, message);
    }

    /// <summary>构造 409 冲突错误。</summary>
    public static ApiException Conflict(string code, string message)
    {
        return new ApiException(409, code, message);
    }
}
