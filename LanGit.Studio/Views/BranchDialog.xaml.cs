using System.Windows;
using LanGit.Studio.Services;

namespace LanGit.Studio.Views;

/// <summary>分支选择与新建对话框。只返回用户意图，实际操作由工作区执行。</summary>
public partial class BranchDialog : Window
{
    /// <summary>以当前分支列表初始化。</summary>
    public BranchDialog(IReadOnlyList<BranchRow> branches)
    {
        InitializeComponent();
        BranchGrid.ItemsSource = branches;
        BranchGrid.SelectedItem = branches.FirstOrDefault(x => x.IsCurrent)
                                  ?? branches.FirstOrDefault();
    }

    /// <summary>是否选择新建分支。</summary>
    public bool CreateNew { get; private set; }

    /// <summary>待切换的已有分支名。</summary>
    public string? SelectedBranchName { get; private set; }

    /// <summary>待创建的新分支名。</summary>
    public string? NewBranchName { get; private set; }

    /// <summary>切换到选中分支。</summary>
    private void Switch_Click(object sender, RoutedEventArgs e)
    {
        if (BranchGrid.SelectedItem is not BranchRow branch)
        {
            MessageBox.Show("请先选择分支。", "分支", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (branch.IsCurrent)
        {
            MessageBox.Show("已经是当前分支。", "分支", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        CreateNew = false;
        SelectedBranchName = branch.Name;
        DialogResult = true;
        Close();
    }

    /// <summary>新建并切换。</summary>
    private void Create_Click(object sender, RoutedEventArgs e)
    {
        var name = NewBranchBox.Text.Trim();
        if (name.Length == 0)
        {
            MessageBox.Show("请输入新分支名。", "分支", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        CreateNew = true;
        NewBranchName = name;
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
