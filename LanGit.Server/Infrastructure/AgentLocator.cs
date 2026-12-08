namespace LanGit.Server.Infrastructure;

/// <summary>
/// Agent 可执行文件定位器。
/// 发布环境要求 Server 与 Agent 位于同一目录；开发环境回退到 Agent 项目的构建输出，
/// 避免构建 Server 时覆盖正在运行的 Agent 导致文件锁冲突。
/// </summary>
public static class AgentLocator
{
    /// <summary>查找可用的 LanGit.Agent.exe；找不到返回 null。</summary>
    public static string? FindExecutable()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "LanGit.Agent.exe");
        if (File.Exists(local))
        {
            return local;
        }

        var directory = new DirectoryInfo(
            AppContext.BaseDirectory.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar));
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "LanGit.slnx")))
            {
                foreach (var configuration in new[] { "Debug", "Release" })
                {
                    foreach (var framework in new[] { "net10.0", "net10.0-windows" })
                    {
                        var candidate = Path.Combine(
                            directory.FullName,
                            "LanGit.Agent",
                            "bin",
                            configuration,
                            framework,
                            "LanGit.Agent.exe");
                        if (File.Exists(candidate))
                        {
                            return Path.GetFullPath(candidate);
                        }
                    }
                }

                break;
            }

            directory = directory.Parent;
        }

        return null;
    }
}
