using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using LanGit.Shared;
using LanGit.Studio.Services;
using Microsoft.Win32;

namespace LanGit.Studio.Views;

/// <summary>
/// 工作区：服务器仓库列表、本地仓库、工作区变更、提交历史、拉取与推送。
/// 网络操作走 git.exe，本地状态与提交历史走 LibGit2Sharp。
/// </summary>
public partial class WorkspaceView : UserControl
{
    private readonly ApiClient _api;
    private readonly UserDto _user;
    private readonly SystemInfoDto _system;
    private readonly StudioConfigService _configService;
    private GitCli _gitCli;
    private string? _currentPath;
    private string? _prePullHeadSha;
    private bool _wasCleanBeforePull;

    /// <summary>创建并加载工作区。</summary>
    public WorkspaceView(LoginContext context, StudioConfigService configService)
    {
        _api = context.Api;
        _user = context.User;
        _system = context.System;
        _configService = configService;
        _gitCli = new GitCli(
            configService.Config.GitPath,
            configService.Config.SshPrivateKeyPath,
            configService.KnownHostsPath);
        InitializeComponent();
        ServerUserText.Text =
            $"{context.User.DisplayName}（{context.User.Role}） @ {context.Api.ServerUrl}";
        Loaded += async (_, _) => await InitializeAsync();
    }

    /// <summary>请求退出登录。</summary>
    public event EventHandler? LogoutRequested;

    /// <summary>初始化：加载服务器仓库与本地仓库。</summary>
    private async Task InitializeAsync()
    {
        await LoadServerRepositoriesAsync();
        LoadLocalRepositories();
        if (_configService.Config.LocalRepositories.FirstOrDefault(Directory.Exists) is { } first)
        {
            await OpenRepositoryAsync(first);
        }
    }

    /// <summary>加载服务器仓库列表。</summary>
    private async Task LoadServerRepositoriesAsync()
    {
        try
        {
            ServerRepoList.ItemsSource = await _api.GetRepositoriesAsync();
            StatusText.Text = "已加载服务器仓库列表。";
        }
        catch (ApiClientException ex) when (ex.Code == Shared.ApiErrorCodes.AuthTokenExpired)
        {
            MessageBox.Show("登录已失效，请重新登录。", "会话过期", MessageBoxButton.OK, MessageBoxImage.Warning);
            LogoutRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            StatusText.Text = "加载仓库列表失败：" + ex.Message;
        }
    }

    /// <summary>刷新本地仓库列表。</summary>
    private void LoadLocalRepositories()
    {
        var paths = _configService.Config.LocalRepositories
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        LocalRepoList.ItemsSource = paths;
        if (_currentPath is not null)
        {
            LocalRepoList.SelectedItem = paths.FirstOrDefault(
                x => string.Equals(x, _currentPath, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>克隆选中仓库。</summary>
    private async void Clone_Click(object sender, RoutedEventArgs e)
    {
        if (ServerRepoList.SelectedItem is not RepositoryDto repo)
        {
            StatusText.Text = "请先选择服务器仓库。";
            return;
        }

        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "source",
            "repos");
        Directory.CreateDirectory(root);
        var dialog = new OpenFolderDialog
        {
            Title = "选择克隆父目录",
            InitialDirectory = root,
            Multiselect = false,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var target = Path.Combine(dialog.FolderName, repo.Name);
        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            MessageBox.Show("目标目录已存在且不为空。", "无法克隆", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var url = BuildCloneUrl(repo);
            StatusText.Text = "正在克隆 " + repo.Name + "...";
            Progress.Value = 0;
            var progress = CreateProgress();
            await _gitCli.CloneAsync(url, target, progress);
            StatusText.Text = "克隆完成。";
            await OpenRepositoryAsync(target);
        }
        catch (GitOperationException ex)
        {
            MessageBox.Show(ex.Message, "克隆失败", MessageBoxButton.OK, MessageBoxImage.Error);
            StatusText.Text = "克隆失败。";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "克隆失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>打开已有本地仓库目录。</summary>
    private async void OpenExisting_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择本地 Git 仓库目录",
            Multiselect = false,
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        if (!GitLocal.IsValid(dialog.FolderName))
        {
            MessageBox.Show("该目录不是有效的 Git 仓库。", "打开仓库", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        await OpenRepositoryAsync(dialog.FolderName);
    }

    /// <summary>双击本地仓库打开。</summary>
    private async void LocalRepoList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (LocalRepoList.SelectedItem is string path)
        {
            await OpenRepositoryAsync(path);
        }
    }

    /// <summary>从本地列表移除选中路径（不删除磁盘文件）。</summary>
    private void RemoveLocal_Click(object sender, RoutedEventArgs e)
    {
        if (LocalRepoList.SelectedItem is not string path)
        {
            return;
        }

        _configService.Config.LocalRepositories.RemoveAll(
            x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase));
        _configService.Save();
        if (string.Equals(_currentPath, path, StringComparison.OrdinalIgnoreCase))
        {
            _currentPath = null;
            ChangeGrid.ItemsSource = null;
            HistoryGrid.ItemsSource = null;
            BranchText.Text = string.Empty;
            AheadBehindText.Text = string.Empty;
            CommitDetailBox.Clear();
        }

        LoadLocalRepositories();
    }

    /// <summary>打开仓库并刷新数据。</summary>
    private async Task OpenRepositoryAsync(string path)
    {
        if (!GitLocal.IsValid(path))
        {
            MessageBox.Show("该目录不是有效的 Git 仓库：" + path, "打开仓库", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!_configService.Config.LocalRepositories.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            _configService.Config.LocalRepositories.Add(path);
            _configService.Save();
        }

        _currentPath = path;
        _prePullHeadSha = null;
        _wasCleanBeforePull = false;
        LoadLocalRepositories();
        await RefreshRepositoryAsync(fetchRemote: true);
    }

    /// <summary>刷新工作区、历史、分支与冲突状态。</summary>
    private async Task RefreshRepositoryAsync(bool fetchRemote = false)
    {
        var path = _currentPath;
        if (path is null)
        {
            StatusText.Text = "尚未选择本地仓库。";
            return;
        }

        if (fetchRemote && _gitCli.IsAvailable)
        {
            try
            {
                await _gitCli.FetchAsync(path);
            }
            catch
            {
                // 拉取统计是增强信息，抓取失败不阻塞工作区刷新。
            }
        }

        try
        {
            var changes = await Task.Run(() => GitLocal.GetChanges(path));
            var history = await Task.Run(() => GitLocal.GetHistory(path));
            var branches = await Task.Run(() => GitLocal.GetBranches(path));
            var conflicts = await Task.Run(() => GitLocal.GetConflicts(path));

            ChangeGrid.ItemsSource = changes;
            HistoryGrid.ItemsSource = history;

            var current = branches.FirstOrDefault(x => x.IsCurrent);
            BranchText.Text = "分支：" + (current?.Name ?? GitLocal.GetCurrentBranch(path));
            AheadBehindText.Text = current is null
                ? string.Empty
                : $"领先 {current.Ahead ?? 0} / 落后 {current.Behind ?? 0}";

            if (conflicts.Count > 0)
            {
                ConflictText.Text = "存在合并冲突：" + string.Join("、", conflicts.Take(8))
                                    + (conflicts.Count > 8 ? " 等" : string.Empty);
                ConflictPanel.Visibility = Visibility.Visible;
                AbortMergeButton.IsEnabled = _wasCleanBeforePull && _prePullHeadSha is not null;
            }
            else
            {
                ConflictPanel.Visibility = Visibility.Collapsed;
            }

            StatusText.Text = $"已刷新：{DateTime.Now:HH:mm:ss}";
        }
        catch (Exception ex)
        {
            StatusText.Text = "刷新失败：" + ex.Message;
        }
    }

    /// <summary>手动刷新。</summary>
    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await RefreshRepositoryAsync(fetchRemote: true);
    }

    /// <summary>全部暂存。</summary>
    private async void StageAll_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath is null || ChangeGrid.ItemsSource is not IEnumerable<ChangeRow> rows)
        {
            return;
        }

        var paths = rows.Select(x => x.Path).ToList();
        if (paths.Count == 0)
        {
            return;
        }

        try
        {
            await Task.Run(() => GitLocal.Stage(_currentPath, paths));
            await RefreshRepositoryAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = "暂存失败：" + ex.Message;
        }
    }

    /// <summary>暂存选中文件。</summary>
    private async void StageSelected_Click(object sender, RoutedEventArgs e)
    {
        await StageOrUnstageAsync(stage: true);
    }

    /// <summary>取消暂存选中文件。</summary>
    private async void UnstageSelected_Click(object sender, RoutedEventArgs e)
    {
        await StageOrUnstageAsync(stage: false);
    }

    private async Task StageOrUnstageAsync(bool stage)
    {
        if (_currentPath is null)
        {
            return;
        }

        var rows = ChangeGrid.SelectedItems.OfType<ChangeRow>().ToList();
        if (rows.Count == 0)
        {
            StatusText.Text = "请先在工作区列表中选择文件。";
            return;
        }

        try
        {
            var paths = rows.Select(x => x.Path).ToList();
            await Task.Run(() =>
            {
                if (stage)
                {
                    GitLocal.Stage(_currentPath, paths);
                }
                else
                {
                    GitLocal.Unstage(_currentPath, paths);
                }
            });
            await RefreshRepositoryAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = (stage ? "暂存" : "取消暂存") + "失败：" + ex.Message;
        }
    }

    /// <summary>提交暂存内容。</summary>
    private async void Commit_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath is null)
        {
            return;
        }

        var message = CommitMessageBox.Text.Trim();
        if (message.Length == 0)
        {
            MessageBox.Show("请输入提交信息。", "提交", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var name = string.IsNullOrWhiteSpace(_configService.Config.GitName)
            ? (_user.DisplayName.Length > 0 ? _user.DisplayName : _user.UserName)
            : _configService.Config.GitName;
        var email = string.IsNullOrWhiteSpace(_configService.Config.GitEmail)
            ? (_user.Email ?? _user.UserName + "@lan")
            : _configService.Config.GitEmail;

        try
        {
            await Task.Run(() => GitLocal.Commit(_currentPath, message, name, email));
            CommitMessageBox.Clear();
            StatusText.Text = "提交成功。";
            await RefreshRepositoryAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "提交失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>拉取远程提交。</summary>
    private async void Pull_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath is null)
        {
            StatusText.Text = "请先打开本地仓库。";
            return;
        }

        try
        {
            if (GitLocal.IsDirty(_currentPath))
            {
                if (MessageBox.Show(
                        "工作区有未提交变更。是否丢弃这些变更后继续拉取？\n选择“否”将取消拉取。",
                        "拉取",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    return;
                }

                await Task.Run(() => GitLocal.DiscardAllChanges(_currentPath));
            }

            _wasCleanBeforePull = true;
            _prePullHeadSha = await Task.Run(() => GitLocal.GetHeadSha(_currentPath));
            var branch = await Task.Run(() => GitLocal.GetCurrentBranch(_currentPath));
            StatusText.Text = "正在拉取...";
            Progress.Value = 0;
            var progress = CreateProgress();
            try
            {
                await _gitCli.PullAsync(_currentPath, branch, progress);
            }
            catch (GitOperationException ex)
            {
                await RefreshRepositoryAsync();
                if (ConflictPanel.Visibility == Visibility.Visible)
                {
                    StatusText.Text = "拉取产生合并冲突，请手工解决或中止合并。";
                }
                else
                {
                    MessageBox.Show(ex.Message, "拉取失败", MessageBoxButton.OK, MessageBoxImage.Error);
                }

                return;
            }

            await RefreshRepositoryAsync();
            StatusText.Text = ConflictPanel.Visibility == Visibility.Visible
                ? "拉取完成，但存在冲突。"
                : "拉取完成。";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "拉取失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>推送当前分支。</summary>
    private async void Push_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath is null)
        {
            StatusText.Text = "请先打开本地仓库。";
            return;
        }

        try
        {
            var branch = await Task.Run(() => GitLocal.GetCurrentBranch(_currentPath));
            StatusText.Text = "正在推送...";
            Progress.Value = 0;
            var progress = CreateProgress();
            await _gitCli.PushAsync(_currentPath, branch, progress);
            await RefreshRepositoryAsync();
            StatusText.Text = "推送完成。";
        }
        catch (GitOperationException ex)
        {
            MessageBox.Show(ex.Message, "推送失败", MessageBoxButton.OK, MessageBoxImage.Error);
            StatusText.Text = "推送失败。";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "推送失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>切换或新建分支。</summary>
    private async void Branch_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath is null)
        {
            StatusText.Text = "请先打开本地仓库。";
            return;
        }

        try
        {
            var branches = await Task.Run(() => GitLocal.GetBranches(_currentPath));
            var dialog = new BranchDialog(branches) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            if (dialog.CreateNew)
            {
                await Task.Run(() => GitLocal.CreateAndCheckoutBranch(_currentPath, dialog.NewBranchName!));
            }
            else if (!string.IsNullOrWhiteSpace(dialog.SelectedBranchName))
            {
                await Task.Run(() => GitLocal.CheckoutBranch(_currentPath, dialog.SelectedBranchName));
            }

            await RefreshRepositoryAsync();
            StatusText.Text = "分支操作完成。";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "分支操作失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>客户端设置。</summary>
    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new StudioSettingsWindow(_configService.Config)
        {
            Owner = Window.GetWindow(this),
        };
        if (dialog.ShowDialog() != true || dialog.Result is null)
        {
            return;
        }

        var result = dialog.Result;
        var config = _configService.Config;
        config.GitName = result.GitName;
        config.GitEmail = result.GitEmail;
        config.GitPath = result.GitPath;
        config.SshPrivateKeyPath = result.SshPrivateKeyPath;
        config.SshPublicKeyPath = result.SshPublicKeyPath;
        _configService.Save();
        _gitCli = new GitCli(config.GitPath, config.SshPrivateKeyPath, _configService.KnownHostsPath);

        try
        {
            SshKeyManager.EnsureKeyPair(config.SshPrivateKeyPath, config.SshPublicKeyPath);
            await SshKeyManager.EnsureUploadedAsync(
                _api,
                config.SshPublicKeyPath,
                Environment.MachineName);
            StatusText.Text = "设置已保存，SSH 公钥已同步。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "设置已保存，但公钥同步失败：" + ex.Message;
        }
    }

    /// <summary>查看选中提交的详情与差异。</summary>
    private async void History_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_currentPath is null || HistoryGrid.SelectedItem is not CommitRow row)
        {
            return;
        }

        try
        {
            var detail = await Task.Run(() => GitLocal.GetCommitDetail(_currentPath, row.Sha));
            CommitDetailBox.Text =
                $"提交：{detail.Sha}{Environment.NewLine}" +
                $"作者：{detail.Author}{Environment.NewLine}" +
                $"时间：{detail.When}{Environment.NewLine}{Environment.NewLine}" +
                $"{detail.Message}{Environment.NewLine}{Environment.NewLine}" +
                detail.Diff;
        }
        catch (Exception ex)
        {
            CommitDetailBox.Text = "读取提交详情失败：" + ex.Message;
        }
    }

    /// <summary>打开选中变更所在文件夹。</summary>
    private void OpenChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath is null || ChangeGrid.SelectedItem is not ChangeRow row)
        {
            return;
        }

        try
        {
            var fullPath = Path.Combine(_currentPath, row.Path);
            if (File.Exists(fullPath))
            {
                Process.Start("explorer.exe", $"/select,\"{fullPath}\"");
            }
            else
            {
                Process.Start("explorer.exe", _currentPath);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "打开文件夹失败：" + ex.Message;
        }
    }

    /// <summary>中止合并：仅当拉取前工作区干净时可用。</summary>
    private async void AbortMerge_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath is null || _prePullHeadSha is null)
        {
            return;
        }

        if (!_wasCleanBeforePull)
        {
            MessageBox.Show(
                "拉取前工作区已有未提交内容，不能自动中止合并，请手工解决冲突。",
                "中止合并",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (MessageBox.Show(
                "中止合并会把仓库硬重置到拉取前的提交，未提交内容会丢失。是否继续？",
                "中止合并",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            var sha = _prePullHeadSha;
            await Task.Run(() => GitLocal.AbortMerge(_currentPath, sha));
            _prePullHeadSha = null;
            _wasCleanBeforePull = false;
            await RefreshRepositoryAsync();
            StatusText.Text = "已中止合并。";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "中止合并失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>退出登录。</summary>
    private void Logout_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("确定退出登录？", "LanGit Studio", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes)
        {
            return;
        }

        LogoutRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>根据连接地址构造 SSH 克隆地址，避免依赖服务端猜测的主机名。</summary>
    private string BuildCloneUrl(RepositoryDto repo)
    {
        var host = new Uri(_api.ServerUrl).Host;
        return $"ssh://{_system.SshUser}@{host}:{_system.SshPort}/{repo.Name}.git";
    }

    /// <summary>创建把 Git 进度映射到 UI 的进度回调。</summary>
    private IProgress<GitProgress> CreateProgress()
    {
        return new Progress<GitProgress>(value =>
        {
            if (value.Percent > 0)
            {
                Progress.Value = value.Percent;
            }

            if (!string.IsNullOrWhiteSpace(value.Text))
            {
                StatusText.Text = value.Text;
            }
        });
    }
}
