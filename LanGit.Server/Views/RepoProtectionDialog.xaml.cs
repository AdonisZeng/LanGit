using System.Collections.ObjectModel;
using System.Windows;
using LanGit.Server.Data;
using LanGit.Server.Services;
using LanGit.Shared;

namespace LanGit.Server.Views;

/// <summary>
/// 保护分支配置对话框。列表内所有分支共享“禁止直推/禁止强推”开关，
/// 与一期精确分支名的简化模型一致。
/// </summary>
public partial class RepoProtectionDialog : Window
{
    private readonly RepositoryDto _repository;
    private readonly RepositoryService _repos;
    private readonly User _admin;
    private readonly ObservableCollection<string> _patterns = new();

    /// <summary>创建保护分支对话框。</summary>
    public RepoProtectionDialog(RepositoryDto repository, RepositoryService repos, User admin)
    {
        _repository = repository;
        _repos = repos;
        _admin = admin;
        InitializeComponent();
        HeaderText.Text = $"仓库 {repository.Name} 的保护分支";
        PatternList.ItemsSource = _patterns;
        Loaded += async (_, _) => await LoadAsync();
    }

    /// <summary>加载现有保护分支。</summary>
    private async Task LoadAsync()
    {
        try
        {
            var items = await _repos.GetProtectionAsync(_repository.Id).ConfigureAwait(true);
            _patterns.Clear();
            foreach (var item in items)
            {
                _patterns.Add(item.Pattern);
            }

            if (items.Count > 0)
            {
                BlockDirectCheck.IsChecked = items[0].BlockDirectPush;
                BlockForceCheck.IsChecked = items[0].BlockForcePush;
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "加载失败：" + ex.Message;
        }
    }

    /// <summary>添加分支名。</summary>
    private void Add_Click(object sender, RoutedEventArgs e)
    {
        var pattern = PatternBox.Text.Trim();
        if (pattern.Length == 0)
        {
            return;
        }

        if (!_patterns.Contains(pattern))
        {
            _patterns.Add(pattern);
        }

        PatternBox.Clear();
    }

    /// <summary>移除选中的分支名。</summary>
    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (PatternList.SelectedItem is string pattern)
        {
            _patterns.Remove(pattern);
        }
    }

    /// <summary>保存整份列表。</summary>
    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var items = _patterns
                .Select(x => new ProtectedBranchDto(
                    x,
                    BlockDirectCheck.IsChecked == true,
                    BlockForceCheck.IsChecked == true))
                .ToList();
            await _repos.SetProtectionAsync(_admin, _repository.Id, items).ConfigureAwait(true);
            StatusText.Text = "保护分支已保存。";
        }
        catch (Exception ex)
        {
            StatusText.Text = "保存失败：" + ex.Message;
        }
    }

    /// <summary>关闭对话框。</summary>
    private void Close_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
