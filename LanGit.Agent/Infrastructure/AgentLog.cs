using System.Globalization;
using System.Text;

namespace LanGit.Agent.Infrastructure;

/// <summary>
/// Agent 文件日志。日志目录由 agent.json 指定，lanssh 可写。
/// 单日文件超过 10MB 后停止写入并写一条截断标记，防止被利用刷盘。
/// </summary>
internal static class AgentLog
{
    private const long MaxBytes = Shared.LanGitConstants.AgentLogMaxBytes;

    private static readonly object Sync = new();
    private static string? _directory;
    private static string? _dateStamp;
    private static bool _truncated;

    /// <summary>初始化日志目录；重复调用只更新目录。</summary>
    public static void Initialize(string directory)
    {
        lock (Sync)
        {
            _directory = directory;
        }
    }

    /// <summary>记录信息级日志。</summary>
    public static void Info(string message)
    {
        Write("INFO", message);
    }

    /// <summary>记录警告级日志。</summary>
    public static void Warn(string message)
    {
        Write("WARN", message);
    }

    /// <summary>记录错误级日志。</summary>
    public static void Error(string message)
    {
        Write("ERROR", message);
    }

    /// <summary>写入日志；任何异常都被吞掉，绝不影响 Git 传输。</summary>
    private static void Write(string level, string message)
    {
        try
        {
            lock (Sync)
            {
                if (_directory is null)
                {
                    return;
                }

                Directory.CreateDirectory(_directory);
                var today = DateTime.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                if (_dateStamp != today)
                {
                    _dateStamp = today;
                    _truncated = false;
                }

                var path = Path.Combine(_directory, $"agent-{today}.log");
                var info = new FileInfo(path);
                if (info.Exists && info.Length >= MaxBytes)
                {
                    if (!_truncated)
                    {
                        _truncated = true;
                        File.AppendAllText(
                            path,
                            $"{DateTime.UtcNow:O} [WARN] 日志达到 {MaxBytes} 字节，已停止写入。{Environment.NewLine}",
                            Encoding.UTF8);
                    }

                    return;
                }

                File.AppendAllText(
                    path,
                    $"{DateTime.UtcNow:O} [{level}] {message}{Environment.NewLine}",
                    Encoding.UTF8);
            }
        }
        catch
        {
            // 文件日志是尽力而为的诊断手段，失败不能改变 Git 传输语义。
        }
    }
}
