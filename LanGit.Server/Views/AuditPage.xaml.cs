using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using LanGit.Server.Services;
using LanGit.Shared;
using Microsoft.Extensions.DependencyInjection;

namespace LanGit.Server.Views;

/// <summary>审计查询页面。支持仓库、用户、结果与时间范围过滤及分页。</summary>
public partial class AuditPage : System.Windows.Controls.UserControl, IRefreshablePage
{
    private int _page = 1;
    private int _pageSize = LanGitConstants.DefaultPageSize;
    private int _total;

    /// <summary>创建审计页面。</summary>
    public AuditPage()
    {
        InitializeComponent();
    }

    /// <summary>默认加载第一页。</summary>
    public Task RefreshAsync()
    {
        return LoadPageAsync(reset: false);
    }

    /// <summary>执行查询。</summary>
    private async void Query_Click(object sender, RoutedEventArgs e)
    {
        await LoadPageAsync(reset: true);
    }

    /// <summary>重置过滤条件。</summary>
    private async void Reset_Click(object sender, RoutedEventArgs e)
    {
        RepoIdBox.Clear();
        UserIdBox.Clear();
        ResultCombo.SelectedIndex = 0;
        FromPicker.SelectedDate = null;
        ToPicker.SelectedDate = null;
        await LoadPageAsync(reset: true);
    }

    /// <summary>上一页。</summary>
    private async void Prev_Click(object sender, RoutedEventArgs e)
    {
        if (_page > 1)
        {
            _page--;
            await LoadPageAsync(reset: false);
        }
    }

    /// <summary>下一页。</summary>
    private async void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_page * _pageSize < _total)
        {
            _page++;
            await LoadPageAsync(reset: false);
        }
    }

    /// <summary>加载当前页数据。</summary>
    private async Task LoadPageAsync(bool reset)
    {
        if (reset)
        {
            _page = 1;
        }

        try
        {
            int? repoId = int.TryParse(RepoIdBox.Text.Trim(), out var repoValue) ? repoValue : null;
            int? userId = int.TryParse(UserIdBox.Text.Trim(), out var userValue) ? userValue : null;
            var result = ResultCombo.SelectedIndex switch
            {
                1 => "Success",
                2 => "Rejected",
                _ => null,
            };
            DateTime? from = FromPicker.SelectedDate?.Date;
            DateTime? to = ToPicker.SelectedDate?.Date.AddDays(1).AddSeconds(-1);

            await App.WithScopeAsync(async services =>
            {
                var data = await services.GetRequiredService<AuditService>()
                    .QueryAsync(repoId, userId, result, from, to, _page, _pageSize)
                    .ConfigureAwait(true);
                AuditGrid.ItemsSource = data.Items;
                _total = data.Total;
                _page = data.Page;
                _pageSize = data.PageSize;
                var totalPages = Math.Max(1, (int)Math.Ceiling(_total / (double)_pageSize));
                StatusText.Text = string.Format(
                    CultureInfo.InvariantCulture,
                    "第 {0} / {1} 页，共 {2} 条记录。",
                    _page,
                    totalPages,
                    _total);
                PrevButton.IsEnabled = _page > 1;
                NextButton.IsEnabled = _page * _pageSize < _total;
            }).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText.Text = "查询失败：" + ex.Message;
        }
    }
}
