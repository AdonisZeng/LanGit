using System.Windows;
using LanGit.Server.Data;
using LanGit.Server.Services;
using LanGit.Shared;

namespace LanGit.Server.Views;

/// <summary>
/// 仓库成员管理对话框。使用页面创建的作用域服务，关闭后由页面释放。
/// </summary>
public partial class RepoMembersDialog : Window
{
    private readonly RepositoryDto _repository;
    private readonly RepositoryService _repos;
    private readonly UserService _users;
    private readonly User _admin;

    /// <summary>创建成员对话框。</summary>
    public RepoMembersDialog(
        RepositoryDto repository,
        RepositoryService repos,
        UserService users,
        User admin)
    {
        _repository = repository;
        _repos = repos;
        _users = users;
        _admin = admin;
        InitializeComponent();
        HeaderText.Text = $"仓库 {repository.Name} 的成员";
        AccessCombo.SelectedIndex = 1;
        Loaded += async (_, _) => await LoadAsync();
    }

    /// <summary>加载用户与成员。</summary>
    private async Task LoadAsync()
    {
        try
        {
            var users = await _users.ListAsync(1, LanGitConstants.MaxPageSize).ConfigureAwait(true);
            UserCombo.ItemsSource = users.Items;
            if (UserCombo.Items.Count > 0)
            {
                UserCombo.SelectedIndex = 0;
            }

            MembersGrid.ItemsSource = await _repos.GetMembersAsync(_repository.Id).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText.Text = "加载失败：" + ex.Message;
        }
    }

    /// <summary>添加或更新成员级别。</summary>
    private async void SaveMember_Click(object sender, RoutedEventArgs e)
    {
        if (UserCombo.SelectedItem is not UserDto user)
        {
            StatusText.Text = "请先选择用户。";
            return;
        }

        var access = (AccessCombo.SelectedItem as System.Windows.Controls.ComboBoxItem)?.Content?.ToString()
                     ?? "Read";
        try
        {
            await _repos.SetMemberAsync(
                    _admin,
                    _repository.Id,
                    user.Id,
                    new SetMemberRequest(access))
                .ConfigureAwait(true);
            StatusText.Text = $"已设置 {user.UserName} 为 {access}。";
            await LoadAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = "保存失败：" + ex.Message;
        }
    }

    /// <summary>移除选中成员。</summary>
    private async void RemoveMember_Click(object sender, RoutedEventArgs e)
    {
        if (MembersGrid.SelectedItem is not RepoMemberDto member)
        {
            StatusText.Text = "请先在列表中选中成员。";
            return;
        }

        try
        {
            await _repos.RemoveMemberAsync(_admin, _repository.Id, member.UserId).ConfigureAwait(true);
            StatusText.Text = $"已移除 {member.UserName}。";
            await LoadAsync();
        }
        catch (Exception ex)
        {
            StatusText.Text = "移除失败：" + ex.Message;
        }
    }

    /// <summary>关闭对话框。</summary>
    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
