using System.Windows;
using System.Windows.Controls;
using LanGit.Server.Services;
using LanGit.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace LanGit.Server.Views;

/// <summary>用户管理页面：创建、编辑、重置密码与查看/吊销公钥。</summary>
public partial class UsersPage : System.Windows.Controls.UserControl, IRefreshablePage
{
    /// <summary>创建用户页面。</summary>
    public UsersPage()
    {
        InitializeComponent();
    }

    /// <summary>加载用户列表。</summary>
    public async Task RefreshAsync()
    {
        try
        {
            await App.WithScopeAsync(async services =>
            {
                var data = await services.GetRequiredService<UserService>()
                    .ListAsync(1, LanGitConstants.MaxPageSize)
                    .ConfigureAwait(true);
                UserGrid.ItemsSource = data.Items;
                StatusText.Text = $"共 {data.Total} 个用户。";
            }).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText.Text = "加载失败：" + ex.Message;
        }
    }

    /// <summary>刷新。</summary>
    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAsync();
    }

    /// <summary>创建用户。</summary>
    private async void Create_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new CreateUserDialog { Owner = Window.GetWindow(this) };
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
                var user = await services.GetRequiredService<UserService>()
                    .CreateAsync(admin, dialog.Request).ConfigureAwait(true);
                StatusText.Text = $"已创建用户 {user.UserName}。" + BuildClientHint(user.UserName);
            }).ConfigureAwait(true);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "创建用户失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>编辑选中用户。</summary>
    private async void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (UserGrid.SelectedItem is not UserDto user)
        {
            StatusText.Text = "请先选择用户。";
            return;
        }

        var dialog = new EditUserDialog(user) { Owner = Window.GetWindow(this) };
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
                await services.GetRequiredService<UserService>()
                    .UpdateAsync(admin, user.Id, dialog.Request).ConfigureAwait(true);
            }).ConfigureAwait(true);
            StatusText.Text = $"已更新用户 {user.UserName}。";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "更新用户失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>重置选中用户密码。</summary>
    private async void ResetPassword_Click(object sender, RoutedEventArgs e)
    {
        if (UserGrid.SelectedItem is not UserDto user)
        {
            StatusText.Text = "请先选择用户。";
            return;
        }

        if (MessageBox.Show(
                $"确定重置用户 {user.UserName} 的密码？\n旧 Token 会立即失效，用户下次登录必须修改密码。",
                "重置密码",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            ResetPasswordResult? result = null;
            await App.WithScopeAsync(async services =>
            {
                var admin = await services.GetRequiredService<UserService>()
                    .FindFirstEnabledAdminAsync().ConfigureAwait(true)
                    ?? throw new InvalidOperationException("未找到启用的管理员。");
                result = await services.GetRequiredService<UserService>()
                    .ResetPasswordAsync(admin, user.Id).ConfigureAwait(true);
            }).ConfigureAwait(true);

            if (result is not null)
            {
                new TemporaryPasswordDialog(
                    result.TemporaryPassword,
                    BuildClientHint(user.UserName))
                {
                    Owner = Window.GetWindow(this),
                }.ShowDialog();
            }

            StatusText.Text = $"已重置用户 {user.UserName} 的密码。"
                              + "客户端用服务器地址 " + ClientAddress() + " 登录。";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "重置密码失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>客户端登录页应填写的服务器地址（按当前端口与本机网卡生成）。</summary>
    private static string ClientAddress()
    {
        return ClientGuideBuilder.PrimaryAddress(
                   ClientGuideBuilder.LanAddresses(),
                   Environment.MachineName)
               + ":" + App.Settings.Config.ApiPort;
    }

    /// <summary>给出该账号在客户端登录页的填写提示。</summary>
    private static string BuildClientHint(string userName)
    {
        return $"客户端登录页填写：服务器地址 {ClientAddress()}，用户名 {userName}。";
    }

    /// <summary>查看并吊销用户公钥。</summary>
    private async void Keys_Click(object sender, RoutedEventArgs e)
    {
        if (UserGrid.SelectedItem is not UserDto user)
        {
            StatusText.Text = "请先选择用户。";
            return;
        }

        try
        {
            using var scope = App.Services!.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserService>();
            var admin = await users.FindFirstEnabledAdminAsync().ConfigureAwait(true)
                        ?? throw new InvalidOperationException("未找到启用的管理员。");
            var dialog = new UserKeysDialog(
                user,
                scope.ServiceProvider.GetRequiredService<SshKeyService>(),
                admin)
            {
                Owner = Window.GetWindow(this),
            };
            dialog.ShowDialog();
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "打开公钥列表失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
