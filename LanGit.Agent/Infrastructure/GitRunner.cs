using System.Diagnostics;
using System.Text;

namespace LanGit.Agent.Infrastructure;

/// <summary>
/// 受控的 Git 子进程执行器。仅用于需要读取结果的辅助命令（如 merge-base、for-each-ref），
/// 传输命令由 ssh-shell 直接继承标准流执行。
/// </summary>
internal static class GitRunner
{
    /// <summary>执行 Git 命令并捕获输出；环境变量从当前进程继承。</summary>
    public static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunAsync(
        string gitPath,
        string workingDirectory,
        IReadOnlyList<string> arguments,
        bool stripGitConfigEnvironment = false)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = gitPath,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (stripGitConfigEnvironment)
        {
            // hooks 继承的 GIT_CONFIG_* 可能被上游注入，辅助命令不应再读取这些配置。
            foreach (var key in startInfo.Environment.Keys.ToList())
            {
                if (key.StartsWith("GIT_CONFIG", StringComparison.OrdinalIgnoreCase)
                    || key.Equals("GIT_CONFIG_PARAMETERS", StringComparison.OrdinalIgnoreCase))
                {
                    startInfo.Environment.Remove(key);
                }
            }
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        process.StandardInput.Close();

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);

        return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }
}
