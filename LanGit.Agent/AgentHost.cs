using LanGit.Agent.Hooks;
using LanGit.Agent.Infrastructure;
using LanGit.Agent.Shell;

namespace LanGit.Agent;

/// <summary>
/// Agent 进程入口。只接受 ssh-shell 与 hook 两种内部调用方式，
/// 不接受任何交互式输入，也不作为用户入口。
/// </summary>
internal static class AgentHost
{
    /// <summary>解析命令行并执行对应模式，返回进程退出码。</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            if (args.Length >= 1 && args[0] == "--ssh-shell")
            {
                var keyId = ParseKeyId(args);
                if (keyId is null)
                {
                    WriteError("缺少 --key-id 参数。");
                    return 2;
                }

                return await new SshShellHandler().RunAsync(keyId.Value).ConfigureAwait(false);
            }

            if (args.Length >= 2 && args[0] == "--hook")
            {
                return args[1] switch
                {
                    "pre-receive" => await new PreReceiveHook().RunAsync().ConfigureAwait(false),
                    "post-receive" => await new PostReceiveHook().RunAsync().ConfigureAwait(false),
                    _ => Usage(),
                };
            }

            return Usage();
        }
        catch (Exception ex)
        {
            AgentLog.Error("未处理异常：" + ex);
            WriteError("内部错误，请联系管理员。");
            return 1;
        }
    }

    /// <summary>从参数列表中提取 --key-id 的值。</summary>
    private static int? ParseKeyId(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--key-id" && int.TryParse(args[i + 1], out var keyId) && keyId > 0)
            {
                return keyId;
            }
        }

        return null;
    }

    /// <summary>输出用法并以专用退出码结束。</summary>
    private static int Usage()
    {
        WriteError("用法：LanGit.Agent --ssh-shell --key-id <id> | --hook pre-receive|post-receive");
        return 2;
    }

    /// <summary>按设计约定，所有错误都写入 stderr 并带统一前缀。</summary>
    internal static void WriteError(string message)
    {
        Console.Error.WriteLine("LanGit: " + message);
    }
}
