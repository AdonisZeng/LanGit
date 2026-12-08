using System.Windows;
using LanGit.Shared;

namespace LanGit.Server.Views;

/// <summary>编辑用户对话框。登录名一期不可修改。</summary>
public partial class EditUserDialog : Window
{
    /// <summary>基于用户 DTO 初始化表单。</summary>
    public EditUserDialog(UserDto user)
    {
        InitializeComponent();
        UserNameText.Text = "登录名：" + user.UserName;
        DisplayBox.Text = user.DisplayName;
        EmailBox.Text = user.Email;
        RoleCombo.SelectedIndex = user.Role switch
        {
            "Admin" => 2,
            "ReadOnly" => 1,
            _ => 0,
        };
        EnabledCheck.IsChecked = user.IsEnabled;
    }

    /// <summary>收集到的更新请求。</summary>
    public UpdateUserRequest? Request { get; private set; }

    /// <summary>保存。</summary>
    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var role = (RoleCombo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Content?.ToString()
                   ?? "Developer";
        Request = new UpdateUserRequest(
            DisplayBox.Text.Trim(),
            string.IsNullOrWhiteSpace(EmailBox.Text) ? null : EmailBox.Text.Trim(),
            role,
            EnabledCheck.IsChecked == true);
        DialogResult = true;
        Close();
    }

    /// <summary>取消。</summary>
    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
