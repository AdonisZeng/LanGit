using System.Text.RegularExpressions;
using System.Windows;
using LanGit.Shared;

namespace LanGit.Studio.Views;

/// <summary>
/// 发布本地仓库到服务器时收集仓库名、描述与默认分支。
/// 只做输入收集与基本格式校验；命名规则以服务端为准，冲突与非法名由服务端返回。
/// </summary>
public partial class PublishRepositoryDialog : Window
{
    private readonly IReadOnlyList<string> _branches;

    /// <summary>创建发布对话框。</summary>
    /// <param name="suggestedName">默认仓库名，通常取本地目录名。</param>
    /// <param name="branches">本地分支名列表，第一项之外的顺序原样展示。</param>
    /// <param name="currentBranch">当前分支，作为默认分支的默认选项。</param>
    public PublishRepositoryDialog(
        string suggestedName,
        IReadOnlyList<string> branches,
        string currentBranch)
    {
        InitializeComponent();
        _branches = branches;
        NameBox.Text = suggestedName;
        BranchBox.ItemsSource = branches;
        BranchBox.SelectedItem = branches.FirstOrDefault(
            b => string.Equals(b, currentBranch, StringComparison.Ordinal)) ?? branches.FirstOrDefault();
        BranchListText.Text = branches.Count == 0 ? "（没有本地分支）" : string.Join("\n", branches);
        Loaded += (_, _) => NameBox.Focus();
    }

    /// <summary>确认后的建仓请求；点击发布后有效。</summary>
    public CreateRepositoryRequest? Request { get; private set; }

    /// <summary>校验并生成建仓请求。</summary>
    private void Publish_Click(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (name.Length == 0)
        {
            ErrorText.Text = "请输入仓库名。";
            return;
        }

        if (name.Length > 64 || !NameRegex().IsMatch(name))
        {
            ErrorText.Text = "仓库名不合法：字母或数字开头，最长 64 位，仅允许字母、数字、点、下划线和连字符。";
            return;
        }

        if (BranchBox.SelectedItem is not string defaultBranch || defaultBranch.Length == 0)
        {
            ErrorText.Text = "请选择默认分支。";
            return;
        }

        Request = new CreateRepositoryRequest(
            name,
            string.IsNullOrWhiteSpace(DescriptionBox.Text) ? null : DescriptionBox.Text.Trim(),
            defaultBranch);
        DialogResult = true;
        Close();
    }

    /// <summary>取消发布。</summary>
    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    /// <summary>与服务端 RepoName 一致的名称白名单。</summary>
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex NameRegex();
}
