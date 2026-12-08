using System.Windows;
using LanGit.Shared;

namespace LanGit.Server.Views;

/// <summary>创建仓库对话框，只收集输入，实际创建由页面调用服务完成。</summary>
public partial class CreateRepositoryDialog : Window
{
    /// <summary>创建对话框。</summary>
    public CreateRepositoryDialog()
    {
        InitializeComponent();
    }

    /// <summary>收集到的创建请求；点击创建后有效。</summary>
    public CreateRepositoryRequest? Request { get; private set; }

    /// <summary>确认创建。</summary>
    private void Create_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (name.Length == 0)
        {
            MessageBox.Show("请输入仓库名。", "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        Request = new CreateRepositoryRequest(
            name,
            string.IsNullOrWhiteSpace(DescriptionBox.Text) ? null : DescriptionBox.Text.Trim(),
            string.IsNullOrWhiteSpace(DefaultBranchBox.Text) ? "main" : DefaultBranchBox.Text.Trim());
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
