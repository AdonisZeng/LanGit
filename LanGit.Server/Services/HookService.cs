using System.Globalization;
using System.Text;
using LanGit.Core.Paths;
using LanGit.Server.Infrastructure;

namespace LanGit.Server.Services;

/// <summary>
/// 外置 hooks 安装与巡检。hooks 位于 hooks\&lt;repoId&gt;\，
/// 与仓库目录分离，使 lanssh 无法通过写仓库绕过保护。
/// </summary>
public sealed class HookService
{
    private readonly LanPaths _paths;
    private readonly SettingsService _settings;
    private readonly FileLogger _logger;

    /// <summary>创建 hooks 服务。</summary>
    public HookService(SettingsService settings)
    {
        _settings = settings;
        _paths = settings.Paths;
        _logger = settings.Logger;
    }

    /// <summary>安装或覆盖指定仓库的 pre-receive 与 post-receive。</summary>
    public async Task InstallAsync(int repositoryId, CancellationToken cancellationToken = default)
    {
        var hookDir = GetHookDirectory(repositoryId);
        Directory.CreateDirectory(hookDir);
        var agentPath = GetAgentPath();
        await WriteHookAsync(
                Path.Combine(hookDir, "pre-receive"),
                $"#!/bin/sh\nexec \"{agentPath}\" --hook pre-receive\n",
                cancellationToken)
            .ConfigureAwait(false);
        await WriteHookAsync(
                Path.Combine(hookDir, "post-receive"),
                $"#!/bin/sh\nexec \"{agentPath}\" --hook post-receive\n",
                cancellationToken)
            .ConfigureAwait(false);
        ApplyHookAcl(hookDir);
        _logger.Info($"已安装仓库 {repositoryId} 的外置 hooks。");
    }

    /// <summary>检查两个 hook 是否存在且指向当前 Agent；不满足时返回 false。</summary>
    public bool Verify(int repositoryId)
    {
        string agentPath;
        try
        {
            agentPath = GetAgentPath();
        }
        catch
        {
            return false;
        }

        var hookDir = GetHookDirectory(repositoryId);
        return IsValidHook(Path.Combine(hookDir, "pre-receive"), "pre-receive", agentPath)
               && IsValidHook(Path.Combine(hookDir, "post-receive"), "post-receive", agentPath);
    }

    /// <summary>巡检并修复指定仓库；返回是否做过修复。</summary>
    public async Task<bool> EnsureAsync(int repositoryId, CancellationToken cancellationToken = default)
    {
        if (Verify(repositoryId))
        {
            return false;
        }

        _logger.Warn($"仓库 {repositoryId} 的 hooks 缺失或被改动，正在重建。");
        await InstallAsync(repositoryId, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>返回 hooks 目录路径。</summary>
    public string GetHookDirectory(int repositoryId)
    {
        return Path.Combine(_paths.HooksDir, repositoryId.ToString(CultureInfo.InvariantCulture));
    }

    private async Task WriteHookAsync(string path, string content, CancellationToken cancellationToken)
    {
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(
                temp,
                content.Replace("\r\n", "\n"),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken)
            .ConfigureAwait(false);
        File.Move(temp, path, overwrite: true);
    }

    private static bool IsValidHook(string path, string hookName, string agentPath)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var content = File.ReadAllText(path);
            var expectedAgent = agentPath.Replace('\\', '/');
            return content.Contains(expectedAgent, StringComparison.OrdinalIgnoreCase)
                   && content.Contains(hookName, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private string GetAgentPath()
    {
        var path = Infrastructure.AgentLocator.FindExecutable()
                   ?? throw new FileNotFoundException(
                       "未找到 LanGit.Agent.exe，Server 与 Agent 必须位于同一目录。");

        // hooks 是 sh 脚本，反斜杠会被当成转义符，必须使用正斜杠。
        return path.Replace('\\', '/');
    }

    /// <summary>
    /// 设置 hooks 目录 ACL：管理员/SYSTEM 完全控制，lanssh 仅读取与执行。
    /// 失败只记录日志，因为传输层始终 fail-closed 检查文件存在性。
    /// </summary>
    private void ApplyHookAcl(string hookDir)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var startInfo = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "icacls.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add(hookDir);
            startInfo.ArgumentList.Add("/inheritance:r");
            startInfo.ArgumentList.Add("/grant:r");
            startInfo.ArgumentList.Add("*S-1-5-32-544:(OI)(CI)F");
            startInfo.ArgumentList.Add("*S-1-5-18:(OI)(CI)F");
            startInfo.ArgumentList.Add(
                _settings.Config.SshUser + ":(OI)(CI)RX");
            using var process = System.Diagnostics.Process.Start(startInfo);
            process?.WaitForExit(5000);
        }
        catch (Exception ex)
        {
            _logger.Warn($"设置 hooks ACL 失败：{ex.Message}");
        }
    }
}
