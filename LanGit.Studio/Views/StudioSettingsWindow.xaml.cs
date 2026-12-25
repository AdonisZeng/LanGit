using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using LanGit.Shared.Diagnostics;
using LanGit.Shared.Updates;
using LanGit.Studio.Services;
using Microsoft.Win32;

namespace LanGit.Studio.Views;

/// <summary>客户端设置对话框。编辑配置副本，确认后由工作区写回。</summary>
public partial class StudioSettingsWindow : Window
{
    private readonly StudioConfig _config;
    private UpdateCheckResult? _availableUpdate;
    private bool _updateBusy;

    /// <summary>以当前配置初始化。</summary>
    public StudioSettingsWindow(StudioConfig config)
    {
        _config = config.Clone();
        InitializeComponent();
        NameBox.Text = _config.GitName;
        EmailBox.Text = _config.GitEmail;
        GitPathBox.Text = _config.GitPath;
        PrivateKeyBox.Text = _config.SshPrivateKeyPath;
        PublicKeyBox.Text = _config.SshPublicKeyPath;
        KnownHostsBox.Text = App.ConfigService.KnownHostsPath;
        CurrentVersionText.Text = $"当前版本：{AppVersion.Current}";
        LogPathText.Text = string.IsNullOrWhiteSpace(AppLog.CurrentFile)
            ? "日志尚未初始化。"
            : "当前日志文件：" + AppLog.CurrentFile;
    }

    /// <summary>打开日志目录（exe 同级的 logs）。</summary>
    private void OpenLogs_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var directory = string.IsNullOrWhiteSpace(AppLog.Directory)
                ? Path.Combine(AppContext.BaseDirectory, AppLog.FolderName)
                : AppLog.Directory;
            Directory.CreateDirectory(directory);
            Process.Start("explorer.exe", directory);
        }
        catch (Exception ex)
        {
            AppLog.Error("打开日志目录失败。", ex);
            MessageBox.Show("打开日志目录失败：" + ex.Message, "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>清空已信任主机指纹，用于服务器重装或更换主机密钥后重新确认。</summary>
    private void ClearKnownHosts_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(
                this,
                "清除后下次连接服务器会重新显示主机指纹确认。是否继续？",
                "清除已信任主机指纹",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            App.ConfigService.ClearKnownHosts();
            MessageBox.Show(
                this,
                "已清除。下次连接服务器时会重新请求确认主机指纹。",
                "清除已信任主机指纹",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                "清除失败：" + ex.Message,
                "清除已信任主机指纹",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    /// <summary>确认后的配置副本。</summary>
    public StudioConfig? Result { get; private set; }

    /// <summary>浏览 git.exe。</summary>
    private void BrowseGit_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 git.exe",
            Filter = "git.exe|git.exe|所有可执行文件|*.exe",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() == true)
        {
            GitPathBox.Text = dialog.FileName;
        }
    }

    /// <summary>检查 GitHub 最新 Release。</summary>
    private async void CheckUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy)
        {
            return;
        }

        _availableUpdate = null;
        InstallUpdateButton.Visibility = Visibility.Collapsed;
        OpenReleaseButton.Visibility = Visibility.Collapsed;
        ReleaseNotesBox.Visibility = Visibility.Collapsed;
        SetUpdateBusy(true, "正在检查更新...");

        try
        {
            var result = await GitHubUpdateService.CheckAsync(UpdateTarget.Client);
            CurrentVersionText.Text = $"当前版本：{result.CurrentVersion}";
            if (result.IsUpdateAvailable)
            {
                _availableUpdate = result;
                UpdateStatusText.Text =
                    $"发现新版本 {result.LatestVersion}（当前 {result.CurrentVersion}）。";
                InstallUpdateButton.Visibility = Visibility.Visible;
                OpenReleaseButton.Visibility = Visibility.Visible;
                ReleaseNotesBox.Text = result.ReleaseNotes;
                ReleaseNotesBox.Visibility = Visibility.Visible;
            }
            else
            {
                UpdateStatusText.Text = $"当前已是最新版本（{result.CurrentVersion}）。";
            }
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = "检查更新失败：" + ex.Message;
        }
        finally
        {
            SetUpdateBusy(false);
        }
    }

    /// <summary>下载并启动安装程序，成功后退出当前 Studio。</summary>
    private async void InstallUpdate_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy || _availableUpdate is null)
        {
            return;
        }

        if (MessageBox.Show(
                this,
                "将下载并启动安装程序。安装程序启动后 Studio 会退出，安装完成后会自动重新打开。是否继续？",
                "安装更新",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        SetUpdateBusy(true, "正在下载安装包...");
        UpdateProgressBar.Value = 0;
        UpdateProgressBar.Visibility = Visibility.Visible;

        try
        {
            var progress = new Progress<UpdateProgress>(ReportDownloadProgress);
            var path = await GitHubUpdateService
                .DownloadInstallerAsync(_availableUpdate, progress);
            UpdateStatusText.Text = "安装包校验通过，正在启动安装程序...";
            GitHubUpdateService.LaunchInstaller(path, UpdateTarget.Client);

            // 安装器已启动；先解除更新中状态，否则 Closing 守卫会阻止 Application.Shutdown。
            _updateBusy = false;

            // 安装程序需要替换正在运行的 exe，必须让当前进程退出；安装器完成后会重新拉起 Studio。
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = "更新失败：" + ex.Message;
            SetUpdateBusy(false);
        }
    }

    /// <summary>把下载进度映射到状态文本与进度条。</summary>
    private void ReportDownloadProgress(UpdateProgress progress)
    {
        if (progress.Percent is double percent)
        {
            UpdateProgressBar.Value = percent;
        }

        UpdateStatusText.Text = progress.TotalBytes is > 0
            ? $"正在下载：{progress.ReceivedBytes / 1048576d:0.0} / {progress.TotalBytes.Value / 1048576d:0.0} MB"
            : $"已下载：{progress.ReceivedBytes / 1048576d:0.0} MB";
    }

    /// <summary>打开发布页，便于查看完整说明或手动下载。</summary>
    private void OpenRelease_Click(object sender, RoutedEventArgs e)
    {
        var url = _availableUpdate?.ReleasePageUrl ?? UpdateConstants.ReleasesPageUrl;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            UpdateStatusText.Text = "打开发布页失败：" + ex.Message;
        }
    }

    /// <summary>检查或下载期间禁用会关闭窗口的按钮。</summary>
    private void SetUpdateBusy(bool busy, string? status = null)
    {
        _updateBusy = busy;
        CheckUpdateButton.IsEnabled = !busy;
        InstallUpdateButton.IsEnabled = !busy;
        SaveButton.IsEnabled = !busy;
        CancelButton.IsEnabled = !busy;
        if (status is not null)
        {
            UpdateStatusText.Text = status;
        }

        if (!busy)
        {
            UpdateProgressBar.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>更新期间禁止关闭窗口，避免下载任务在后台继续并意外启动安装。</summary>
    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_updateBusy)
        {
            return;
        }

        e.Cancel = true;
        MessageBox.Show(
            this,
            "正在检查或下载更新，请等待完成。",
            "程序更新",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    /// <summary>保存。</summary>
    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(PrivateKeyBox.Text)
            || string.IsNullOrWhiteSpace(PublicKeyBox.Text))
        {
            MessageBox.Show("SSH 私钥与公钥路径不能为空。", "设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _config.GitName = NameBox.Text.Trim();
        _config.GitEmail = EmailBox.Text.Trim();
        _config.GitPath = GitPathBox.Text.Trim();
        _config.SshPrivateKeyPath = PrivateKeyBox.Text.Trim();
        _config.SshPublicKeyPath = PublicKeyBox.Text.Trim();
        Result = _config;
        DialogResult = true;
        Close();
    }

    /// <summary>取消。</summary>
    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        if (_updateBusy)
        {
            return;
        }

        DialogResult = false;
        Close();
    }
}
