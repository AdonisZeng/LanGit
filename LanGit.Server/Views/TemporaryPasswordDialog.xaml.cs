using System.Windows;

namespace LanGit.Server.Views;

/// <summary>显示一次性临时密码，支持复制。</summary>
public partial class TemporaryPasswordDialog : Window
{
    /// <summary>创建对话框；clientHint 为空时不显示客户端接入提示。</summary>
    public TemporaryPasswordDialog(string password, string? clientHint = null)
    {
        InitializeComponent();
        PasswordText.Text = password;
        ClientHintText.Text = clientHint ?? string.Empty;
        ClientHintText.Visibility = string.IsNullOrWhiteSpace(clientHint)
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    /// <summary>复制密码到剪贴板。</summary>
    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(PasswordText.Text);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "复制失败", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>关闭。</summary>
    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
