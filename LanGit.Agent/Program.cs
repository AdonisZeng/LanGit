using System.Globalization;
using LanGit.Shared;

namespace LanGit.Agent;

/// <summary>
/// Agent 进程入口。使用显式 Main 而不是顶层语句，保证异常不会破坏标准流。
/// </summary>
public static class Program
{
    /// <summary>进程入口。</summary>
    public static Task<int> Main(string[] args)
    {
        return AgentHost.RunAsync(args);
    }
}
