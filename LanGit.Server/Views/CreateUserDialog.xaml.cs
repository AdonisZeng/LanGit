using System.Windows;
using LanGit.Shared;

namespace LanGit.Server.Views;

/// <summary>创建用户对话框。</summary>
public partial class CreateUserDialog : Window
{
    /// <summary>创建对话框。</summary>
    public CreateUserDialog()
    {
        InitializeComponent();
        RoleCombo.SelectedIndex = 0;
    }

    /// <summary>收集到的创建请求。</summary>
    public CreateUserRequest? Request { get; private set; }

    /// <summary>确认创建。</summary>
    private void Create_Click(object sender, RoutedEventArgs e)
    {
        if (PasswordBox.Password != ConfirmBox.Password)
        {
            MessageBox.Show("两次输入的密码不一致。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var role = (RoleCombo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Content?.ToString()
                   ?? "Developer";
        Request = new CreateUserRequest(
            NameBox.Text.Trim(),
            DisplayBox.Text.Trim(),
            string.IsNullOrWhiteSpace(EmailBox.Text) ? null : EmailBox.Text.Trim(),
            role,
            PasswordBox.Password);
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
