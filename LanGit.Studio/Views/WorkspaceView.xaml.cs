using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using LanGit.Shared;
using LanGit.Studio.Services;
using LanGit.Ui.Theming;
using Microsoft.Win32;

namespace LanGit.Studio.Views;

/// <summary>右侧栏用到的本地仓库路径条目。</summary>
public sealed record LocalRepoItem(string Name, string Folder, string Path);

/// <summary>右侧栏用到的本地分支条目。</summary>
public sealed record BranchItem(string Name, bool IsCurrent, string AheadText, string BehindText);

/// <summary>审计条目在界面上的短描述。</summary>
public sealed record AuditItem(string ActionText, string Detail);

/// <summary>
/// 工作区：服务器仓库、本地仓库、工作区变更、提交历史、分支与服务器信息。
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
    private bool _isAdmin;
    private List<ChangeRow> _changes = new();
    private List<BranchItem> _branches = new();

    /// <summary>创建并加载工作区。</summary>
    public WorkspaceView(LoginContext context, StudioConfigService configService)
    {
        _api = context.Api;
        _user = context.User;
        _system = context.System;
        _configService = configService;
        _isAdmin = string.Equals(context.User.Role, "Admin", StringComparison.OrdinalIgnoreCase);
        _gitCli = new GitCli(
            configService.Config.GitPath,
            configService.Config.SshPrivateKeyPath,
            configService.KnownHostsPath);
        InitializeComponent();
        ServerUserText.Text = $"{context.User.DisplayName} · {context.User.Role}";
        InfoServerUrl.Text = context.Api.ServerUrl;
        InfoServerVersion.Text = context.System.ServerVersion;
        InfoMinClient.Text = context.System.MinClientVersion;
        InfoSsh.Text = (context.System.SshConfigured ? "就绪 " : "未就绪 ")
                       + context.System.SshUser + " : " + context.System.SshPort;
        if (context.System.SshConfigured)
        {
            InfoSsh.Foreground = (System.Windows.Media.Brush)FindResource("Success");
        }
        else
        {
            InfoSsh.Foreground = (System.Windows.Media.Brush)FindResource("Warning");
        }

        AuditCard.Visibility = _isAdmin ? Visibility.Visible : Visibility.Collapsed;
        Loaded += async (_, _) => await InitializeAsync();
    }

    /// <summary>请求退出登录。</summary>
    public event EventHandler? LogoutRequested;

    /// <summary>初始化：加载服务器仓库与本地仓库。</summary>
    private async Task InitializeAsync()
    {
        await LoadServerRepositoriesAsync();
        LoadLocalRepositories();
        if (_isAdmin)
        {
            await LoadAuditAsync();
        }

        if (_configService.Config.LocalRepositories.FirstOrDefault(Directory.Exists) is { } first)
        {
            await OpenRepositoryAsync(first);
        }
        else
        {
            SetStatus("尚未打开本地仓库。可从左侧服务器仓库克隆，或打开已有目录。", "Info");
        }
    }

    /// <summary>加载服务器仓库列表。</summary>
    private async Task LoadServerRepositoriesAsync()
    {
        try
        {
            var repositories = await _api.GetRepositoriesAsync();
            ServerRepoList.ItemsSource = repositories;
            ServerRepoEmpty.Visibility = repositories.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SetStatus("已加载服务器仓库列表。", "Success");
        }
        catch (ApiClientException ex) when (ex.Code == Shared.ApiErrorCodes.AuthTokenExpired)
        {
            MessageBox.Show("登录已失效，请重新登录。", "会话过期", MessageBoxButton.OK, MessageBoxImage.Warning);
            LogoutRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            SetStatus("加载仓库列表失败：" + ex.Message, "Danger");
        }
    }

    /// <summary>刷新本地仓库列表。</summary>
    private void LoadLocalRepositories()
    {
        var items = _configService.Config.LocalRepositories
            .Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new LocalRepoItem(
                Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar)),
                ShortenPath(path),
                path))
            .ToList();
        LocalRepoList.ItemsSource = items;
        if (_currentPath is not null)
        {
            LocalRepoList.SelectedItem = items.FirstOrDefault(
                x => string.Equals(x.Path, _currentPath, StringComparison.OrdinalIgnoreCase));
        }
    }

    /// <summary>把长路径压缩为 父目录\仓库 形式。</summary>
    private static string ShortenPath(string path)
    {
        var parent = Path.GetDirectoryName(path.TrimEnd(Path.DirectorySeparatorChar));
        if (string.IsNullOrEmpty(parent))
        {
            return path;
        }

        return Path.GetFileName(parent) + " / " + Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
    }

    /// <summary>克隆选中仓库。</summary>
    private async void Clone_Click(object sender, RoutedEventArgs e)
    {
        if (ServerRepoList.SelectedItem is not RepositoryDto repo)
        {
            SetStatus("请先选择服务器仓库。", "Warning");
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
            SetStatus("正在克隆 " + repo.Name + " ...", "Info");
            OperationText.Text = "克隆：" + repo.Name;
            Progress.Value = 0;
            var progress = CreateProgress();
            await _gitCli.CloneAsync(url, target, progress);
            Progress.Value = 100;
            OperationText.Text = "克隆完成。";
            await OpenRepositoryAsync(target);
            SetStatus("克隆完成：" + repo.Name, "Success");
        }
        catch (GitOperationException ex)
        {
            MessageBox.Show(ex.Message, "克隆失败", MessageBoxButton.OK, MessageBoxImage.Error);
            SetStatus("克隆失败。", "Danger");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "克隆失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>服务器仓库双击直接克隆。</summary>
    private void ServerRepoList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (ServerRepoList.SelectedItem is RepositoryDto repo)
        {
            SelectedRepoHint.Text = repo.Description is { Length: > 0 }
                ? repo.Description
                : "默认分支 " + repo.DefaultBranch + " · 状态 " + repo.State;
            RepoCloneUrlText.Text = "ssh://" + _system.SshUser + "@" + new Uri(_api.ServerUrl).Host
                                    + ":" + _system.SshPort + "/" + repo.Name + ".git";
            RepoCloneUrlText.Visibility = Visibility.Visible;
            _ = LoadRepoDetailsAsync(repo);
            Clone_Click(sender, e);
        }
    }

    /// <summary>加载选中仓库的克隆地址、成员与保护分支。</summary>
    private async Task LoadRepoDetailsAsync(RepositoryDto repo)
    {
        try
        {
            var cloneUrl = BuildCloneUrl(repo);
            RepoCloneUrlText.Text = cloneUrl;
            RepoCloneUrlText.Visibility = Visibility.Visible;
            SelectedRepoHint.Text = repo.Description is { Length: > 0 } ? repo.Description : "无描述";
            RepoAccessHint.Text = "我的权限：" + (repo.MyAccess ?? "管理员（未列出成员关系）")
                                  + " · 默认分支 " + repo.DefaultBranch;
        }
        catch
        {
            // 克隆地址由界面本地拼接，失败时不打断操作。
        }

        if (!_isAdmin)
        {
            MemberList.ItemsSource = null;
            ProtectionList.ItemsSource = null;
            RepoAccessHint.Text = "成员列表与保护分支需要管理员权限。";
            return;
        }

        try
        {
            var members = await _api.GetMembersAsync(repo.Id);
            MemberList.ItemsSource = members;
            var protection = await _api.GetProtectionAsync(repo.Id);
            ProtectionList.ItemsSource = protection;
            RepoAccessHint.Text = $"成员 {members.Count} 人 · 保护分支 {protection.Count} 个";
        }
        catch (Exception ex)
        {
            RepoAccessHint.Text = "读取成员或保护分支失败：" + ex.Message;
        }
    }

    /// <summary>加载最近审计（管理员）。</summary>
    private async Task LoadAuditAsync()
    {
        try
        {
            var page = await _api.GetAuditAsync(pageSize: 12);
            AuditList.ItemsSource = page.Items
                .Select(entry => new AuditItem(
                    TranslateAction(entry.Action) + (entry.Result == "Rejected" ? " · 已拒绝" : string.Empty),
                    (entry.UserName ?? "-") + " · " + (entry.RepositoryName ?? "-")
                    + " · " + FormatWhen(entry.OccurredAt)))
                .ToList();
        }
        catch (Exception ex)
        {
            AuditList.ItemsSource = new[] { new AuditItem("读取审计失败", ex.Message) };
        }
    }

    /// <summary>把审计动作枚举名翻译为中文。</summary>
    private static string TranslateAction(string action)
    {
        return action switch
        {
            "Push" => "推送",
            "RejectedPush" => "推送被拒",
            "RepoCreate" => "创建仓库",
            "RepoDelete" => "删除仓库",
            "MemberChange" => "成员变更",
            "ProtectionChange" => "保护分支变更",
            "KeyRevoke" => "吊销公钥",
            "UserCreate" => "创建用户",
            "UserUpdate" => "修改用户",
            "PasswordReset" => "重置密码",
            _ => action,
        };
    }

    /// <summary>把服务端 UTC 时间字符串格式化为本地时间。</summary>
    private static string FormatWhen(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "-";
        }

        return DateTime.TryParse(text, null, System.Globalization.DateTimeStyles.RoundtripKind, out var time)
            ? time.ToLocalTime().ToString("MM-dd HH:mm")
            : text;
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
        if (LocalRepoList.SelectedItem is LocalRepoItem item)
        {
            await OpenRepositoryAsync(item.Path);
        }
    }

    /// <summary>从本地列表移除选中路径（不删除磁盘文件）。</summary>
    private void RemoveLocal_Click(object sender, RoutedEventArgs e)
    {
        if (LocalRepoList.SelectedItem is not LocalRepoItem item)
        {
            return;
        }

        _configService.Config.LocalRepositories.RemoveAll(
            x => string.Equals(x, item.Path, StringComparison.OrdinalIgnoreCase));
        _configService.Save();
        if (string.Equals(_currentPath, item.Path, StringComparison.OrdinalIgnoreCase))
        {
            _currentPath = null;
            _changes = new List<ChangeRow>();
            _branches = new List<BranchItem>();
            RenderChanges();
            RenderBranches();
            HistoryList.ItemsSource = null;
            CurrentRepoName.Text = "未打开仓库";
            CurrentRepoPath.Text = string.Empty;
            BranchText.Text = "—";
            AheadBehindText.Text = string.Empty;
            CommitDetailBox.Clear();
        }

        LoadLocalRepositories();
        SetStatus("已从列表移除：" + item.Name, "Info");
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
        CurrentRepoName.Text = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar));
        CurrentRepoPath.Text = path;
        await RefreshRepositoryAsync(fetchRemote: true);
    }

    /// <summary>刷新工作区、历史、分支与冲突状态。</summary>
    private async Task RefreshRepositoryAsync(bool fetchRemote = false)
    {
        var path = _currentPath;
        if (path is null)
        {
            SetStatus("尚未选择本地仓库。", "Info");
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

            _changes = changes.ToList();
            RenderChanges();
            HistoryList.ItemsSource = history;

            _branches = branches.Select(branch => new BranchItem(
                    branch.Name,
                    branch.IsCurrent,
                    branch.Ahead is > 0 ? "↑" + branch.Ahead : string.Empty,
                    branch.Behind is > 0 ? "↓" + branch.Behind : string.Empty))
                .ToList();
            RenderBranches();

            var current = branches.FirstOrDefault(x => x.IsCurrent);
            BranchText.Text = current?.Name ?? GitLocal.GetCurrentBranch(path);
            AheadBehindText.Text = current is null
                ? string.Empty
                : (current.Ahead ?? 0) == 0 && (current.Behind ?? 0) == 0
                    ? "与远程同步"
                    : $"领先 {current.Ahead ?? 0} 个提交 · 落后 {current.Behind ?? 0} 个提交";

            StatChanges.Text = _changes.Count.ToString();
            StatStaged.Text = _changes.Count(x => x.Staged).ToString();
            StatCommits.Text = history.Count.ToString();
            StatBranches.Text = _branches.Count.ToString();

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

            SyncText.Text = "已刷新 " + DateTime.Now.ToString("HH:mm:ss");
        }
        catch (Exception ex)
        {
            SetStatus("刷新失败：" + ex.Message, "Danger");
        }
    }

    /// <summary>把变更列表渲染到界面并同步空态。</summary>
    private void RenderChanges()
    {
        ChangeList.ItemsSource = _changes;
        ChangeList.Visibility = _changes.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        ChangeEmptyText.Visibility = _changes.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var staged = _changes.Count(x => x.Staged);
        ChangeSummaryText.Text = _changes.Count == 0
            ? "工作区干净"
            : $"共 {_changes.Count} 个变更 · {staged} 个已暂存";
        StagedHintText.Text = staged == 0 ? "暂存区为空" : staged + " 个文件已暂存";
        StatChanges.Text = _changes.Count.ToString();
        StatStaged.Text = staged.ToString();
    }

    /// <summary>把分支列表渲染到界面。</summary>
    private void RenderBranches()
    {
        BranchList.ItemsSource = _branches;
        StatBranches.Text = _branches.Count.ToString();
    }

    /// <summary>手动刷新。</summary>
    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await RefreshRepositoryAsync(fetchRemote: true);
        SetStatus("已刷新仓库状态。", "Success");
    }

    /// <summary>全部暂存。</summary>
    private async void StageAll_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath is null)
        {
            return;
        }

        var paths = _changes.Select(x => x.Path).ToList();
        if (paths.Count == 0)
        {
            return;
        }

        try
        {
            var path = _currentPath;
            await Task.Run(() => GitLocal.Stage(path, paths));
            await RefreshRepositoryAsync();
            SetStatus("已暂存全部变更。", "Success");
        }
        catch (Exception ex)
        {
            SetStatus("暂存失败：" + ex.Message, "Danger");
        }
    }

    /// <summary>取消全部暂存。</summary>
    private async void UnstageAll_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath is null)
        {
            return;
        }

        var paths = _changes.Where(x => x.Staged).Select(x => x.Path).ToList();
        if (paths.Count == 0)
        {
            return;
        }

        try
        {
            var path = _currentPath;
            await Task.Run(() => GitLocal.Unstage(path, paths));
            await RefreshRepositoryAsync();
            SetStatus("已取消全部暂存。", "Success");
        }
        catch (Exception ex)
        {
            SetStatus("取消暂存失败：" + ex.Message, "Danger");
        }
    }

    /// <summary>双击变更行：未暂存则暂存，已暂存则取消暂存。</summary>
    private async void ChangeList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_currentPath is null || ChangeList.SelectedItem is not ChangeRow row)
        {
            return;
        }

        try
        {
            var path = _currentPath;
            var stage = !row.Staged;
            await Task.Run(() =>
            {
                if (stage)
                {
                    GitLocal.Stage(path, new[] { row.Path });
                }
                else
                {
                    GitLocal.Unstage(path, new[] { row.Path });
                }
            });
            await RefreshRepositoryAsync();
        }
        catch (Exception ex)
        {
            SetStatus("变更暂存状态切换失败：" + ex.Message, "Danger");
        }
    }

    /// <summary>提交暂存内容。</summary>
    private async void Commit_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath is null)
        {
            SetStatus("请先打开本地仓库。", "Warning");
            return;
        }

        var message = CommitMessageBox.Text.Trim();
        if (message.Length == 0)
        {
            MessageBox.Show("请输入提交信息。", "提交", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!_changes.Any(x => x.Staged))
        {
            MessageBox.Show("暂存区为空，请先暂存要提交的文件。", "提交", MessageBoxButton.OK, MessageBoxImage.Warning);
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
            var path = _currentPath;
            await Task.Run(() => GitLocal.Commit(path, message, name, email));
            CommitMessageBox.Clear();
            await RefreshRepositoryAsync();
            SetStatus("提交成功。", "Success");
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
            SetStatus("请先打开本地仓库。", "Warning");
            return;
        }

        var path = _currentPath;
        try
        {
            if (GitLocal.IsDirty(path))
            {
                if (MessageBox.Show(
                        "工作区有未提交变更。是否丢弃这些变更后继续拉取？\n选择“否”将取消拉取。",
                        "拉取",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning) != MessageBoxResult.Yes)
                {
                    return;
                }

                await Task.Run(() => GitLocal.DiscardAllChanges(path));
            }

            _wasCleanBeforePull = true;
            _prePullHeadSha = await Task.Run(() => GitLocal.GetHeadSha(path));
            var branch = await Task.Run(() => GitLocal.GetCurrentBranch(path));
            SetStatus("正在拉取...", "Info");
            OperationText.Text = "拉取：" + branch;
            Progress.Value = 0;
            var progress = CreateProgress();
            try
            {
                await _gitCli.PullAsync(path, branch, progress);
            }
            catch (GitOperationException ex)
            {
                await RefreshRepositoryAsync();
                if (ConflictPanel.Visibility == Visibility.Visible)
                {
                    SetStatus("拉取产生合并冲突，请手工解决或中止合并。", "Warning");
                }
                else
                {
                    MessageBox.Show(ex.Message, "拉取失败", MessageBoxButton.OK, MessageBoxImage.Error);
                    SetStatus("拉取失败。", "Danger");
                }

                return;
            }

            Progress.Value = 100;
            await RefreshRepositoryAsync();
            OperationText.Text = "拉取完成。";
            SetStatus(ConflictPanel.Visibility == Visibility.Visible ? "拉取完成，但存在冲突。" : "拉取完成。",
                ConflictPanel.Visibility == Visibility.Visible ? "Warning" : "Success");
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
            SetStatus("请先打开本地仓库。", "Warning");
            return;
        }

        var path = _currentPath;
        try
        {
            var branch = await Task.Run(() => GitLocal.GetCurrentBranch(path));
            SetStatus("正在推送 " + branch + " ...", "Info");
            OperationText.Text = "推送：" + branch;
            Progress.Value = 0;
            var progress = CreateProgress();
            await _gitCli.PushAsync(path, branch, progress);
            Progress.Value = 100;
            await RefreshRepositoryAsync();
            OperationText.Text = "推送完成。";
            SetStatus("推送完成：" + branch, "Success");
        }
        catch (GitOperationException ex)
        {
            MessageBox.Show(ex.Message, "推送失败", MessageBoxButton.OK, MessageBoxImage.Error);
            SetStatus("推送失败。", "Danger");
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
            SetStatus("请先打开本地仓库。", "Warning");
            return;
        }

        try
        {
            var path = _currentPath;
            var branches = await Task.Run(() => GitLocal.GetBranches(path));
            var dialog = new BranchDialog(branches) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() != true)
            {
                return;
            }

            if (dialog.CreateNew)
            {
                await Task.Run(() => GitLocal.CreateAndCheckoutBranch(path, dialog.NewBranchName!));
            }
            else if (!string.IsNullOrWhiteSpace(dialog.SelectedBranchName))
            {
                await Task.Run(() => GitLocal.CheckoutBranch(path, dialog.SelectedBranchName));
            }

            await RefreshRepositoryAsync();
            SetStatus("分支操作完成。", "Success");
            MainTabs.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "分支操作失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>切换到分支页双击的分支。</summary>
    private async void BranchList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_currentPath is null || BranchList.SelectedItem is not BranchItem item || item.IsCurrent)
        {
            return;
        }

        await SwitchBranchAsync(item.Name);
    }

    /// <summary>切换到分支页选中的分支。</summary>
    private async void BranchSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath is null || BranchList.SelectedItem is not BranchItem item)
        {
            SetStatus("请先在分支列表中选择一个分支。", "Warning");
            return;
        }

        await SwitchBranchAsync(item.Name);
    }

    /// <summary>执行分支切换并刷新。</summary>
    private async Task SwitchBranchAsync(string name)
    {
        var path = _currentPath;
        if (path is null)
        {
            return;
        }

        try
        {
            await Task.Run(() => GitLocal.CheckoutBranch(path, name));
            await RefreshRepositoryAsync();
            SetStatus("已切换到分支 " + name, "Success");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "切换分支失败", MessageBoxButton.OK, MessageBoxImage.Error);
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
            SetStatus("设置已保存，SSH 公钥已同步。", "Success");
        }
        catch (Exception ex)
        {
            SetStatus("设置已保存，但公钥同步失败：" + ex.Message, "Warning");
        }
    }

    /// <summary>查看选中提交的详情与差异。</summary>
    private async void HistoryList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_currentPath is null || HistoryList.SelectedItem is not CommitRow row)
        {
            return;
        }

        try
        {
            var path = _currentPath;
            var detail = await Task.Run(() => GitLocal.GetCommitDetail(path, row.Sha));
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

    /// <summary>切到历史页时自动选中第一条提交。</summary>
    private void MainTabs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MainTabs.SelectedIndex != 1)
        {
            return;
        }

        if (HistoryList.SelectedItem is null && HistoryList.Items.Count > 0)
        {
            HistoryList.SelectedIndex = 0;
        }
    }

    /// <summary>选中服务器仓库时刷新右栏的仓库详情。</summary>
    private void ServerRepoList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ServerRepoList.SelectedItem is RepositoryDto repo)
        {
            _ = LoadRepoDetailsAsync(repo);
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
            var path = _currentPath;
            var sha = _prePullHeadSha;
            await Task.Run(() => GitLocal.AbortMerge(path, sha));
            _prePullHeadSha = null;
            _wasCleanBeforePull = false;
            await RefreshRepositoryAsync();
            SetStatus("已中止合并。", "Success");
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "中止合并失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>工具栏主题切换：立即生效并写入本地配置，下次启动沿用。</summary>
    private void ThemeToggle_Changed(object? sender, AppTheme mode)
    {
        _configService.Config.Theme = ThemeManager.Name(mode);
        _configService.Save();
        TitleBarTheme.Apply(Window.GetWindow(this)!);
        SetStatus(mode == AppTheme.Dark ? "已切换到深色模式。" : "已切换到浅色模式。", "Info");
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

    /// <summary>更新状态栏文本与状态点颜色。</summary>
    private void SetStatus(string text, string brushKey)
    {
        StatusText.Text = text;
        if (TryFindResource(brushKey) is System.Windows.Media.Brush brush)
        {
            StatusDot.Fill = brush;
        }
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
                OperationText.Text = value.Text;
            }
        });
    }
}
