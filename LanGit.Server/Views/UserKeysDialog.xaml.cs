using System.Windows;
using LanGit.Server.Data;
using LanGit.Server.Services;
using LanGit.Shared;

namespace LanGit.Server.Views;

/// <summary>管理员查看与吊销用户公钥的对话框。</summary>
public partial class UserKeysDialog : Window
{
    private readonly UserDto _user;
    private readonly SshKeyService _keys;
    private readonly User _admin;

    /// <summary>创建对话框。</summary>
    public UserKeysDialog(UserDto user, SshKeyService keys, User admin)
    {
        _user = user;
        _keys = keys;
        _admin = admin;
        InitializeComponent();
        HeaderText.Text = $"用户 {user.UserName} 的公钥";
        Loaded += async (_, _) => await LoadAsync();
    }

    /// <summary>加载公钥列表。</summary>
    private async Task LoadAsync()
    {
        try
        {
            KeyGrid.ItemsSource = await _keys.GetKeysForAdminAsync(_user.Id).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText.Text = "加载失败：" + ex.Message;
        }
    }

    /// <summary>吊销选中公钥。</summary>
    private async void Revoke_Click(object sender, RoutedEventArgs e)
    {
        if (KeyGrid.SelectedItem is not SshKeyDto key)
        {
            StatusText.Text = "请先选择公钥。";
            return;
        }

        if (key.RevokedBy == "Admin")
        {
            StatusText.Text = "该公钥已被管理员吊销。";
            return;
        }

        if (MessageBox.Show(
                $"确定吊销公钥 {key.Title}？\n该指纹将永久占位，用户不能重新上传同一把公钥。",
                "吊销公钥",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await _keys.AdminRevokeAsync(_admin, _user.Id, key.Id).ConfigureAwait(true);
            StatusText.Text = "公钥已吊销。";
            await LoadAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = "吊销失败：" + ex.Message;
        }
    }

    /// <summary>关闭。</summary>
    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
