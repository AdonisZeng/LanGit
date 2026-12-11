using System.Globalization;
using System.Text;
using LanGit.Shared.Updates;

namespace LanGit.Shared.Diagnostics;

/// <summary>
/// 进程级运行日志。每次启动在 exe 同级 logs 目录新建一个按年月日时分秒命名的 .txt 文件，
/// 只追加写当前会话文件，并在启动时清理超过保留期的历史日志，避免目录膨胀。
/// 日志写入绝不抛出异常影响主流程；目录不可写时退回到 %LOCALAPPDATA%\LanGit\logs。
/// </summary>
public static class AppLog
{
    /// <summary>日志目录名，位于 exe 同级。</summary>
    public const string FolderName = "logs";

    private static readonly object Sync = new();

    /// <summary>会话日志文件名规则：<名称>-yyyyMMdd-HHmmss 或 <名称>-yyyyMMdd-HHmmss-序号。</summary>
    private static readonly System.Text.RegularExpressions.Regex SessionFileNamePattern = new(
        @"^.+?-\d{8}-\d{6}(-\d+)?$",
        System.Text.RegularExpressions.RegexOptions.Compiled
        | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static string _appName = "LanGit";
    private static string _directory = string.Empty;
    private static string _filePath = string.Empty;
    private static bool _initialized;
    private static bool _usingFallbackDirectory;
    private static bool _writeFailureReported;

    /// <summary>当前日志目录。</summary>
    public static string Directory => _directory;

    /// <summary>当前会话日志文件；未初始化时为空。</summary>
    public static string CurrentFile => _filePath;

    /// <summary>是否已完成初始化。</summary>
    public static bool IsInitialized => _initialized;

    /// <summary>是否因 exe 目录不可写而退回到用户目录。</summary>
    public static bool UsingFallbackDirectory => _usingFallbackDirectory;

    /// <summary>
    /// 初始化日志系统：创建目录、新建本次启动的日志文件，并清理过期日志。
    /// 重复调用无副作用。
    /// </summary>
    /// <param name="appName">文件名前缀，例如 server / studio / agent。</param>
    /// <param name="directory">日志目录；为空时使用 exe 同级的 logs。</param>
    /// <param name="retentionDays">历史日志保留天数。</param>
    public static void Initialize(
        string appName,
        string? directory = null,
        int retentionDays = LanGitConstants.LogRetentionDays)
    {
        lock (Sync)
        {
            if (_initialized)
            {
                return;
            }

            _appName = string.IsNullOrWhiteSpace(appName) ? "LanGit" : appName.Trim();
            _directory = ResolveDirectory(directory);
            if (!EnsureDirectory(_directory))
            {
                _directory = ResolveDirectory(null, forceFallback: true);
                _usingFallbackDirectory = true;
                EnsureDirectory(_directory);
            }

            _filePath = CreateSessionFile();
            _initialized = true;
            WriteHeader();
            CleanupOldLogs(retentionDays);
        }
    }

    /// <summary>记录信息级日志。</summary>
    public static void Info(string message) => Write("INFO", message);

    /// <summary>记录警告级日志。</summary>
    public static void Warn(string message) => Write("WARN", message);

    /// <summary>记录错误级日志。</summary>
    public static void Error(string message) => Write("ERROR", message);

    /// <summary>记录错误级日志并附带异常堆栈。</summary>
    public static void Error(string message, Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        Write("ERROR", message + Environment.NewLine + exception);
    }

    /// <summary>记录调试级日志。</summary>
    public static void Debug(string message) => Write("DEBUG", message);

    /// <summary>
    /// 删除当前目录中最后写入时间早于保留期的日志文件。
    /// 只处理本组件写入的 *.txt，且跳过当前会话文件。
    /// </summary>
    public static void CleanupOldLogs(int retentionDays = LanGitConstants.LogRetentionDays)
    {
        if (retentionDays <= 0)
        {
            return;
        }

        try
        {
            var directory = _directory;
            if (string.IsNullOrWhiteSpace(directory) || !System.IO.Directory.Exists(directory))
            {
                return;
            }

            var threshold = DateTime.Now.AddDays(-retentionDays);
            foreach (var file in System.IO.Directory.EnumerateFiles(directory, "*.txt"))
            {
                try
                {
                    // 只清理本组件生成的文件（<名称>-yyyyMMdd-HHmmss[-n].txt），
                    // 避免误删用户自己放进 logs 目录的文本。
                    if (!SessionFileNamePattern.IsMatch(System.IO.Path.GetFileNameWithoutExtension(file)))
                    {
                        continue;
                    }

                    if (System.IO.File.GetLastWriteTime(file) >= threshold)
                    {
                        continue;
                    }

                    if (string.Equals(file, _filePath, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    System.IO.File.Delete(file);
                }
                catch
                {
                    // 单个文件被占用时跳过，不影响其他文件的清理。
                }
            }
        }
        catch
        {
            // 清理失败不影响主流程。
        }
    }

    /// <summary>写入一行日志；任何失败都退化为调试输出。</summary>
    private static void Write(string level, string message)
    {
        var line = string.Format(
            CultureInfo.InvariantCulture,
            "{0:yyyy-MM-dd HH:mm:ss.fff} [{1}] {2}{3}",
            DateTime.Now,
            level,
            message,
            Environment.NewLine);

        lock (Sync)
        {
            try
            {
                if (!_initialized || string.IsNullOrWhiteSpace(_filePath))
                {
                    System.Diagnostics.Debug.WriteLine(line);
                    return;
                }

                System.IO.File.AppendAllText(_filePath, line, Encoding.UTF8);
            }
            catch (Exception exception)
            {
                if (!_writeFailureReported)
                {
                    _writeFailureReported = true;
                    System.Diagnostics.Debug.WriteLine(line);
                    System.Diagnostics.Debug.WriteLine("日志写入失败：" + exception.Message);
                }
            }
        }
    }

    /// <summary>解析日志目录；默认 exe 同级 logs。</summary>
    private static string ResolveDirectory(string? directory, bool forceFallback = false)
    {
        if (!forceFallback && !string.IsNullOrWhiteSpace(directory))
        {
            try
            {
                return System.IO.Path.GetFullPath(directory);
            }
            catch
            {
                // 非法路径退回默认目录。
            }
        }

        if (!forceFallback)
        {
            // 单文件发布时 AppContext.BaseDirectory 指向 exe 所在目录，
            // 但优先用 ProcessPath 更可靠（例如被快捷方式以不同工作目录启动）。
            var exeDirectory = System.IO.Path.GetDirectoryName(Environment.ProcessPath ?? string.Empty);
            var baseDirectory = string.IsNullOrWhiteSpace(exeDirectory)
                ? AppContext.BaseDirectory
                : exeDirectory;
            if (!string.IsNullOrWhiteSpace(baseDirectory))
            {
                return System.IO.Path.Combine(baseDirectory, FolderName);
            }
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return System.IO.Path.Combine(local, "LanGit", FolderName);
    }

    /// <summary>确保目录存在且可写；不可写时返回 false。</summary>
    private static bool EnsureDirectory(string directory)
    {
        try
        {
            System.IO.Directory.CreateDirectory(directory);
            var probe = System.IO.Path.Combine(
                directory,
                ".lanssh-write-" + Guid.NewGuid().ToString("N") + ".tmp");
            using (var stream = new System.IO.FileStream(
                       probe,
                       System.IO.FileMode.CreateNew,
                       System.IO.FileAccess.Write,
                       System.IO.FileShare.None))
            {
                stream.WriteByte(0);
            }

            System.IO.File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>按年月日时分秒新建本次启动的日志文件；同一秒内重复启动追加序号。</summary>
    private static string CreateSessionFile()
    {
        var path = string.Empty;
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            path = System.IO.Path.Combine(_directory, _appName + "-" + stamp + ".txt");
            var index = 1;
            while (System.IO.File.Exists(path))
            {
                path = System.IO.Path.Combine(
                    _directory,
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}-{1}-{2}.txt",
                        _appName,
                        stamp,
                        index));
                index++;
            }
        }
        catch
        {
            // 文件名生成失败时保持空路径，日志退化为调试输出。
        }

        return path;
    }

    /// <summary>写入启动横幅，便于从日志判断版本与运行环境。</summary>
    private static void WriteHeader()
    {
        Write("INFO", "================ 会话开始 ================");
        Write("INFO", "程序：" + _appName);
        Write("INFO", "版本：" + AppVersion.Current);
        Write("INFO", "日志文件：" + _filePath);
        if (_usingFallbackDirectory)
        {
            Write("WARN", "exe 目录不可写，日志已退回到用户目录：" + _directory);
        }

        Write("INFO", "程序目录：" + AppContext.BaseDirectory);
        Write("INFO", "进程路径：" + (Environment.ProcessPath ?? "未知"));
        Write("INFO", "计算机：" + Environment.MachineName);
        Write("INFO", "当前用户：" + Environment.UserName);
        Write("INFO", "操作系统：" + Environment.OSVersion.VersionString);
        Write("INFO", "运行时：" + Environment.Version);
        Write("INFO", "启动时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
    }
}
