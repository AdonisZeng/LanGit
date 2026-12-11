using System.Diagnostics;
using System.Globalization;
using System.Text;
using LanGit.Shared.Diagnostics;

namespace LanGit.Server.Infrastructure;

/// <summary>
/// 服务端日志适配器。真正的写入由 <see cref="AppLog"/> 统一负责：
/// 日志落在 exe 同级的 logs 目录，每次启动一个新 .txt 文件，超过保留期自动清理。
/// 保留本类是为了让各处依赖注入与调用签名不变，同时不记录密码、Token 与私钥。
/// </summary>
public sealed class FileLogger
{
    private readonly string _category;

    /// <summary>指定日志分类（server / agent 等），仅用于区分来源。</summary>
    public FileLogger(string directory, string prefix = "server")
    {
        // directory 参数保留只为兼容既有构造调用；日志目录统一由 AppLog 决定。
        _category = string.IsNullOrWhiteSpace(prefix) ? "server" : prefix;
    }

    /// <summary>当前会话日志文件路径。</summary>
    public string CurrentFile => AppLog.CurrentFile;

    /// <summary>记录信息级日志。</summary>
    public void Info(string message)
    {
        AppLog.Info("[" + _category + "] " + message);
    }

    /// <summary>记录警告级日志。</summary>
    public void Warn(string message)
    {
        AppLog.Warn("[" + _category + "] " + message);
    }

    /// <summary>记录错误级日志。</summary>
    public void Error(string message)
    {
        AppLog.Error("[" + _category + "] " + message);
    }

    /// <summary>删除超过保留天数的历史日志文件。</summary>
    public void CleanupOldLogs(int retentionDays)
    {
        AppLog.CleanupOldLogs(retentionDays);
    }
}

/// <summary>
/// 单次外部命令执行结果。TimedOut 用于把“超时”与“命令返回非零”区分开，
/// 否则调用方无法判断是权限问题还是主进程被安全软件阻塞。
/// </summary>
public sealed record ShellResult(
    int ExitCode,
    bool TimedOut,
    string StandardOutput,
    string StandardError)
{
    /// <summary>合并后的输出，已去除首尾空白。</summary>
    public string Output => (StandardOutput + StandardError).Trim();

    /// <summary>命令是否正常退出。</summary>
    public bool Success => !TimedOut && ExitCode == 0;
}

/// <summary>
/// 外部命令执行辅助。所有参数通过 ArgumentList 传入，避免拼接命令行导致注入。
/// </summary>
public static class ShellRunner
{
    /// <summary>超时时的退出码，与普通失败区分。</summary>
    public const int TimeoutExitCode = -1;

    /// <summary>执行命令并捕获输出；超时返回 -1，与命令自身返回的 -1 通过 TimedOut 区分。</summary>
    public static async Task<(int ExitCode, string Output)> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        int timeoutMs = 30000,
        CancellationToken cancellationToken = default)
    {
        var result = await RunDetailedAsync(fileName, arguments, timeoutMs, cancellationToken)
            .ConfigureAwait(false);
        return (result.TimedOut ? TimeoutExitCode : result.ExitCode, result.Output);
    }

    /// <summary>执行命令并返回完整结果，区分超时、外部取消与正常退出。</summary>
    public static Task<ShellResult> RunDetailedAsync(
        string fileName,
        IEnumerable<string> arguments,
        int timeoutMs = 30000,
        CancellationToken cancellationToken = default)
    {
        return RunDetailedAsync(fileName, arguments, timeoutMs, cancellationToken, null);
    }

    /// <summary>
    /// 执行命令并返回完整结果，支持附加环境变量。
    /// 敏感参数（如临时密码）通过环境变量传递，避免出现在命令行与日志中。
    /// </summary>
    public static async Task<ShellResult> RunDetailedAsync(
        string fileName,
        IEnumerable<string> arguments,
        int timeoutMs,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, string?>? environment)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (environment is not null)
        {
            foreach (var pair in environment)
            {
                startInfo.Environment[pair.Key] = pair.Value ?? string.Empty;
            }
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            process.Start();
        }
        catch (Exception exception)
        {
            return new ShellResult(-1, false, string.Empty, "无法启动 " + fileName + "：" + exception.Message);
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutMs);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderrTask = process.StandardError.ReadToEndAsync(CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
                // 进程可能已退出。
            }

            var canceled = cancellationToken.IsCancellationRequested;
            var partial = await ReadPartialAsync(stdoutTask, stderrTask).ConfigureAwait(false);
            return canceled
                ? new ShellResult(-1, false, partial.Stdout, partial.Stderr + "命令已取消。")
                : new ShellResult(
                    TimeoutExitCode,
                    true,
                    partial.Stdout,
                    partial.Stderr + string.Format(
                        CultureInfo.InvariantCulture,
                        "{0} 在 {1} ms 内没有返回，已强制结束。",
                        fileName,
                        timeoutMs));
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return new ShellResult(process.ExitCode, false, stdout, stderr);
    }

    /// <summary>执行 PowerShell 脚本；返回退出码与合并输出。</summary>
    public static Task<(int ExitCode, string Output)> RunPowerShellAsync(
        string script,
        int timeoutMs = 30000,
        CancellationToken cancellationToken = default)
    {
        return RunAsync(
            "powershell.exe",
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script },
            timeoutMs,
            cancellationToken);
    }

    /// <summary>执行 PowerShell 脚本并返回完整结果。</summary>
    public static Task<ShellResult> RunPowerShellDetailedAsync(
        string script,
        int timeoutMs = 30000,
        CancellationToken cancellationToken = default)
    {
        return RunDetailedAsync(
            "powershell.exe",
            new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", script },
            timeoutMs,
            cancellationToken);
    }

    /// <summary>尽力读取被杀进程残留的输出，避免超时信息丢失去向。</summary>
    private static async Task<(string Stdout, string Stderr)> ReadPartialAsync(
        Task<string> stdoutTask,
        Task<string> stderrTask)
    {
        try
        {
            var completed = Task.WhenAll(stdoutTask, stderrTask);
            await Task.WhenAny(completed, Task.Delay(500)).ConfigureAwait(false);
            var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
            var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty;
            return (stdout, stderr);
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }
}
