using System.Reflection;

namespace LanGit.Shared.Updates;

/// <summary>
/// 当前进程入口程序集的显示版本。
/// 发布时由 build.ps1 的 -Version 注入，避免版本常量与安装包脱节。
/// </summary>
public static class AppVersion
{
    /// <summary>当前版本字符串，例如 0.1.0。</summary>
    public static string Current { get; } = Resolve();

    /// <summary>当前版本的解析结果；无法解析时为 0.0.0。</summary>
    public static SemanticVersion Parsed { get; } =
        SemanticVersion.TryParse(Current, out var version) ? version : new SemanticVersion(0, 0, 0);

    private static string Resolve()
    {
        var assembly = Assembly.GetEntryAssembly() ?? typeof(AppVersion).Assembly;
        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            // -p:Version 可能附加 +commit 元数据，显示与比较都只保留语义版本部分。
            var plus = informational.IndexOf('+');
            return plus >= 0 ? informational[..plus] : informational;
        }

        var assemblyVersion = assembly.GetName().Version;
        if (assemblyVersion is null)
        {
            return "0.0.0";
        }

        return $"{assemblyVersion.Major}.{Math.Max(0, assemblyVersion.Minor)}.{Math.Max(0, assemblyVersion.Build)}";
    }
}
