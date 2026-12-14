using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using LanGit.Server.Data;
using LanGit.Server.Services;
using LanGit.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace LanGit.Server.Views;

/// <summary>仓库管理页面：列表、创建、删除、维护、成员与保护分支。</summary>
public partial class RepositoriesPage : System.Windows.Controls.UserControl, IRefreshablePage
{
    /// <summary>创建仓库页面。</summary>
    public RepositoriesPage()
    {
        InitializeComponent();
    }

    /// <summary>加载仓库列表。</summary>
    public async Task RefreshAsync()
    {
        try
        {
            await App.WithScopeAsync(async services =>
            {
                var admin = await services.GetRequiredService<UserService>()
                    .FindFirstEnabledAdminAsync().ConfigureAwait(true);
                if (admin is null)
                {
                    RepoGrid.ItemsSource = Array.Empty<RepositoryDto>();
                    StatusText.Text = "尚未创建管理员。";
                    return;
                }

                RepoGrid.ItemsSource = await services.GetRequiredService<RepositoryService>()
                    .ListVisibleAsync(admin).ConfigureAwait(true);
                StatusText.Text = $"共 {RepoGrid.Items.Count} 个仓库。";
            }).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText.Text = "加载失败：" + ex.Message;
        }
    }

    /// <summary>刷新按钮。</summary>
    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAsync();
    }

    /// <summary>创建仓库。</summary>
    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new CreateRepositoryDialog { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true || dialog.Request is null)
        {
            return;
        }

        try
        {
            await App.WithScopeAsync(async services =>
            {
                var admin = await services.GetRequiredService<UserService>()
                    .FindFirstEnabledAdminAsync().ConfigureAwait(true)
                    ?? throw new InvalidOperationException("未找到启用的管理员。");
                var repo = await services.GetRequiredService<RepositoryService>()
                    .CreateAsync(admin, dialog.Request).ConfigureAwait(true);
                StatusText.Text = $"已创建仓库 {repo.Name}。克隆地址：{repo.CloneUrl}";
            }).ConfigureAwait(true);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "创建仓库失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>删除选中仓库。</summary>
    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (GetSelected() is not RepositoryDto repo)
        {
            StatusText.Text = "请先选择仓库。";
            return;
        }

        if (MessageBox.Show(
                $"确定删除仓库 {repo.Name}？\n仓库会移入回收目录，数据库记录会删除。",
                "删除仓库",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await App.WithScopeAsync(async services =>
            {
                var admin = await services.GetRequiredService<UserService>()
                    .FindFirstEnabledAdminAsync().ConfigureAwait(true)
                    ?? throw new InvalidOperationException("未找到启用的管理员。");
                await services.GetRequiredService<RepositoryService>()
                    .DeleteAsync(admin, repo.Id).ConfigureAwait(true);
            }).ConfigureAwait(true);
            StatusText.Text = $"仓库 {repo.Name} 已删除。";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "删除仓库失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>立即维护选中仓库。</summary>
    private async void Maintenance_Click(object sender, RoutedEventArgs e)
    {
        if (GetSelected() is not RepositoryDto repo)
        {
            StatusText.Text = "请先选择仓库。";
            return;
        }

        if (MessageBox.Show(
                $"立即对 {repo.Name} 执行 git gc？\n维护期间新推送会被拒绝。",
                "仓库维护",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await App.WithScopeAsync(async services =>
            {
                var admin = await services.GetRequiredService<UserService>()
                    .FindFirstEnabledAdminAsync().ConfigureAwait(true)
                    ?? throw new InvalidOperationException("未找到启用的管理员。");
                await services.GetRequiredService<RepositoryService>()
                    .MaintenanceAsync(admin, repo.Id).ConfigureAwait(true);
            }).ConfigureAwait(true);
            StatusText.Text = $"仓库 {repo.Name} 维护完成。";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "维护失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>打开成员管理。</summary>
    private async void Members_Click(object sender, RoutedEventArgs e)
    {
        if (GetSelected() is not RepositoryDto repo)
        {
            StatusText.Text = "请先选择仓库。";
            return;
        }

        try
        {
            using var scope = App.Services!.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserService>();
            var admin = await users.FindFirstEnabledAdminAsync().ConfigureAwait(true)
                        ?? throw new InvalidOperationException("未找到启用的管理员。");
            var dialog = new RepoMembersDialog(
                repo,
                scope.ServiceProvider.GetRequiredService<RepositoryService>(),
                users,
                admin)
            {
                Owner = Window.GetWindow(this),
            };
            dialog.ShowDialog();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "打开成员管理失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>打开保护分支配置。</summary>
    private async void Protection_Click(object sender, RoutedEventArgs e)
    {
        if (GetSelected() is not RepositoryDto repo)
        {
            StatusText.Text = "请先选择仓库。";
            return;
        }

        try
        {
            using var scope = App.Services!.CreateScope();
            var admin = await scope.ServiceProvider.GetRequiredService<UserService>()
                            .FindFirstEnabledAdminAsync().ConfigureAwait(true)
                        ?? throw new InvalidOperationException("未找到启用的管理员。");
            var dialog = new RepoProtectionDialog(
                repo,
                scope.ServiceProvider.GetRequiredService<RepositoryService>(),
                admin)
            {
                Owner = Window.GetWindow(this),
            };
            dialog.ShowDialog();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "打开保护分支失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>在资源管理器中打开裸仓库目录。</summary>
    private void OpenDirectory_Click(object sender, RoutedEventArgs e)
    {
        if (GetSelected() is not RepositoryDto repo)
        {
            StatusText.Text = "请先选择仓库。";
            return;
        }

        try
        {
            // 仓库可能已被迁移到自定义存储位置，必须按库里的真实路径打开，不能假定在默认根目录下。
            var path = string.IsNullOrWhiteSpace(repo.DiskPath)
                ? System.IO.Path.Combine(App.Settings.Paths.ReposDir, repo.Name + ".git")
                : repo.DiskPath;
            Process.Start("explorer.exe", path);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "打开目录失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>复制克隆地址。</summary>
    private void CopyCloneUrl_Click(object sender, RoutedEventArgs e)
    {
        if (GetSelected() is not RepositoryDto repo)
        {
            StatusText.Text = "请先选择仓库。";
            return;
        }

        try
        {
            Clipboard.SetText(repo.CloneUrl);
            StatusText.Text = "克隆地址已复制：" + repo.CloneUrl;
        }
        catch (Exception ex)
        {
            StatusText.Text = "复制失败：" + ex.Message;
        }
    }

    private RepositoryDto? GetSelected()
    {
        return RepoGrid.SelectedItem as RepositoryDto;
    }
}
