using LanGit.Server.Data;
using LanGit.Server.Infrastructure;
using LanGit.Server.Services;
using LanGit.Shared;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace LanGit.Server.Api;

/// <summary>
/// 进程内 Kestrel 宿主的构建入口。API 与 WPF 管理界面共享同一 DI 容器，
/// 管理界面直接解析服务，不经过 HTTP。
/// </summary>
public static class ApiHost
{
    /// <summary>按当前配置构建 WebApplication；调用方负责 Start/Stop。</summary>
    public static WebApplication Build(SettingsService settings)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ApplicationName = typeof(ApiHost).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.WebHost.UseUrls(
            $"http://{settings.Config.ApiBindAddress}:{settings.Config.ApiPort}");
        builder.Logging.ClearProviders();
        builder.Logging.AddDebug();

        builder.Services.AddSingleton(settings);
        builder.Services.AddSingleton(settings.Paths);
        builder.Services.AddSingleton(settings.Logger);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddDbContext<AppDbContext>(options =>
            options.UseSqlite(DbInitializer.BuildConnectionString(settings.Paths.DbPath)));

        builder.Services.AddScoped<AuditService>();
        builder.Services.AddScoped<UserService>();
        builder.Services.AddScoped<SshKeyService>();
        builder.Services.AddScoped<SshConfigService>();
        builder.Services.AddScoped<HookService>();
        builder.Services.AddScoped<RepositoryService>();
        builder.Services.AddScoped<RepositoryStorageService>();
        builder.Services.AddScoped<AuthService>();
        builder.Services.AddScoped<SystemService>();
        builder.Services.AddScoped<CurrentUserService>();
        builder.Services.AddHostedService<BackgroundTaskService>();

        builder.Services
            .AddControllers()
            .ConfigureApiBehaviorOptions(options =>
            {
                options.InvalidModelStateResponseFactory = context =>
                {
                    var message = string.Join(
                        "；",
                        context.ModelState.Values
                            .SelectMany(x => x.Errors)
                            .Select(x => string.IsNullOrWhiteSpace(x.ErrorMessage)
                                ? "参数不合法。"
                                : x.ErrorMessage));
                    var problem = new ProblemDetails
                    {
                        Status = 400,
                        Title = "参数校验失败",
                        Detail = message,
                    };
                    problem.Extensions["code"] = ApiErrorCodes.ValidationFailed;
                    return new ObjectResult(problem)
                    {
                        StatusCode = 400,
                        ContentTypes = { "application/problem+json" },
                    };
                };
            });

        builder.Services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(options =>
            {
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    // 每次校验都从密钥存储读取，重新生成 JWT 密钥后无需重启 API。
                    IssuerSigningKeyResolver = (_, _, _, _) => new[]
                    {
                        new SymmetricSecurityKey(settings.Secrets.GetJwtKeyBytes()),
                    },
                    ClockSkew = TimeSpan.FromMinutes(1),
                    NameClaimType = "name",
                    RoleClaimType = "role",
                };
                options.Events = new JwtBearerEvents
                {
                    OnChallenge = async context =>
                    {
                        context.HandleResponse();
                        await ApiResponseWriter.WriteProblemAsync(
                                context.HttpContext,
                                401,
                                ApiErrorCodes.AuthTokenExpired,
                                "登录已过期或缺少凭证，请重新登录。")
                            .ConfigureAwait(false);
                    },
                    OnForbidden = async context =>
                    {
                        await ApiResponseWriter.WriteProblemAsync(
                                context.HttpContext,
                                403,
                                ApiErrorCodes.AuthForbidden,
                                "没有执行该操作的权限。")
                            .ConfigureAwait(false);
                    },
                };
            });

        var app = builder.Build();
        app.UseMiddleware<ApiExceptionMiddleware>();
        app.UseMiddleware<ClientVersionMiddleware>();
        app.UseAuthentication();
        app.UseMiddleware<UserStateMiddleware>();
        app.UseAuthorization();
        app.MapControllers();
        return app;
    }
}
