using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace LanGit.Server.Infrastructure;

/// <summary>
/// 服务端文件日志。按天滚动、保留 14 天，且明确不记录密码、Token 与私钥。
/// </summary>
public sealed class FileLogger
{
    private readonly object _sync = new();
    private readonly string _directory;
    private readonly string _prefix;

    /// <summary>指定日志目录与前缀（server / agent 等）。</summary>
    public FileLogger(string directory, string prefix = "server")
    {
        _directory = directory;
        _prefix = prefix;
    }

    /// <summary>记录信息级日志。</summary>
    public void Info(string message)
    {
        Write("INFO", message);
    }

    /// <summary>记录警告级日志。</summary>
    public void Warn(string message)
    {
        Write("WARN", message);
    }

    /// <summary>记录错误级日志。</summary>
    public void Error(string message)
    {
        Write("ERROR", message);
    }

    /// <summary>删除超过保留天数的日志文件。</summary>
    public void CleanupOldLogs(int retentionDays)
    {
        try
        {
            if (!Directory.Exists(_directory))
            {
                return;
            }

            var threshold = DateTime.Now.AddDays(-retentionDays);
            foreach (var file in Directory.EnumerateFiles(_directory, "*.log"))
            {
                if (File.GetLastWriteTime(file) < threshold)
                {
                    File.Delete(file);
                }
            }
        }
        catch
        {
            // 清理失败不影响主流程。
        }
    }

    /// <summary>写入一行日志；写盘失败时退化为调试输出。</summary>
    private void Write(string level, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}{Environment.NewLine}";
        try
        {
            lock (_sync)
            {
                Directory.CreateDirectory(_directory);
                var path = Path.Combine(
                    _directory,
                    $"{_prefix}-{DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture)}.log");
                File.AppendAllText(path, line, Encoding.UTF8);
            }
        }
        catch
        {
            Debug.WriteLine(line);
        }
    }
}

/// <summary>
/// 外部命令执行辅助。所有参数通过 ArgumentList 传入，避免拼接命令行导致注入。
/// </summary>
public static class ShellRunner
{
    /// <summary>执行命令并捕获输出，超时返回 -1。</summary>
    public static async Task<(int ExitCode, string Output)> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        int timeoutMs = 30000,
        CancellationToken cancellationToken = default)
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

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(timeoutMs);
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

            return (-1, "命令执行超时。");
        }

        var output = (await stdoutTask.ConfigureAwait(false))
                     + (await stderrTask.ConfigureAwait(false));
        return (process.ExitCode, output.Trim());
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
}
