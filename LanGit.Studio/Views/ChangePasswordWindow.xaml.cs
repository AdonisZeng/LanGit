using System.Windows;
using LanGit.Shared;
using LanGit.Studio.Services;

namespace LanGit.Studio.Views;

/// <summary>
/// 修改密码窗口。强制改密模式下不能取消或关闭，必须成功修改后才能进入工作区。
/// </summary>
public partial class ChangePasswordWindow : Window
{
    private readonly ApiClient _api;
    private readonly bool _forced;
    private bool _succeeded;

    /// <summary>创建改密窗口。</summary>
    public ChangePasswordWindow(ApiClient api, bool forced)
    {
        _api = api;
        _forced = forced;
        InitializeComponent();
        HintText.Text = forced
            ? "这是临时密码登录，必须修改密码后才能继续使用。"
            : "修改成功后当前会话会自动续期。";
        CancelButton.Visibility = forced ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>修改成功后的登录响应，携带新 Token。</summary>
    public LoginResponse? Response { get; private set; }

    /// <summary>保存新密码。</summary>
    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = string.Empty;
        SaveButton.IsEnabled = false;
        try
        {
            if (NewBox.Password != ConfirmBox.Password)
            {
                ErrorText.Text = "两次输入的新密码不一致。";
                return;
            }

            var response = await _api.ChangePasswordAsync(CurrentBox.Password, NewBox.Password);
            Response = response;
            _succeeded = true;
            DialogResult = true;
            Close();
        }
        catch (ApiClientException ex)
        {
            ErrorText.Text = ex.Message;
        }
        catch (Exception ex)
        {
            ErrorText.Text = "修改失败：" + ex.Message;
        }
        finally
        {
            SaveButton.IsEnabled = true;
        }
    }

    /// <summary>取消（仅非强制模式可用）。</summary>
    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    /// <summary>强制改密时阻止关闭。</summary>
    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_forced && !_succeeded)
        {
            e.Cancel = true;
        }
    }
}
