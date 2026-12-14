using System.Windows;
using System.Windows.Controls;
using LanGit.Server.Data;
using LanGit.Server.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace LanGit.Server.Views;

/// <summary>
/// 客户端接入指引页：把“客户端登录页填什么”“部署还差哪一步”“克隆地址怎么拼”
/// 按服务器当前配置与实际运行状态直接展示出来，第一次部署的人照抄即可。
/// </summary>
public partial class ClientGuidePage : System.Windows.Controls.UserControl, IRefreshablePage
{
    private string _handout = string.Empty;

    /// <summary>创建客户端接入指引页。</summary>
    public ClientGuidePage()
    {
        InitializeComponent();
    }

    /// <summary>重新采集运行状态并刷新页面。</summary>
    public async Task RefreshAsync()
    {
        var config = App.Settings.Config;
        var machine = Environment.MachineName;
        var addresses = ClientGuideBuilder.LanAddresses();
        var primary = ClientGuideBuilder.PrimaryAddress(addresses, machine);

        var sshdRunning = false;
        var accountPresent = false;
        var keysReady = false;
        var agentPresent = false;
        var hooksComplete = true;
        var databaseWritable = true;
        var userCount = 0;
        var adminCount = 0;
        var repositoryCount = 0;
        var adminNames = new List<string>();
        string? sampleRepository = null;
        var warning = string.Empty;

        if (App.Services is null)
        {
            warning = "服务尚未初始化（API 未启动过），以下检查项只能反映配置文件。";
        }
        else
        {
            try
            {
                await App.WithScopeAsync(async services =>
                {
                    var health = await services.GetRequiredService<SystemService>()
                        .GetHealthAsync().ConfigureAwait(true);
                    sshdRunning = health.SshdRunning;
                    accountPresent = health.SshAccountPresent;
                    keysReady = health.SshKeysReady;
                    agentPresent = health.AgentPresent;
                    hooksComplete = health.HooksComplete;
                    databaseWritable = health.DatabaseWritable;

                    var db = services.GetRequiredService<AppDbContext>();
                    var users = services.GetRequiredService<UserService>();
                    userCount = await users.CountAsync().ConfigureAwait(true);
                    adminCount = await users.CountEnabledAdminsAsync().ConfigureAwait(true);
                    // 直接查库而不是翻页，避免管理员超过一页时漏掉用户名。
                    adminNames.AddRange(await db.Users
                        .AsNoTracking()
                        .Where(x => x.IsEnabled && x.Role == "Admin")
                        .OrderBy(x => x.Id)
                        .Select(x => x.UserName)
                        .ToListAsync()
                        .ConfigureAwait(true));

                    repositoryCount = await db.Repositories.CountAsync().ConfigureAwait(true);
                    sampleRepository = await db.Repositories
                        .AsNoTracking()
                        .OrderBy(x => x.Name)
                        .Select(x => x.Name)
                        .FirstOrDefaultAsync().ConfigureAwait(true);
                }).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                warning = "读取运行状态失败：" + ex.Message;
            }
        }

        var facts = new GuideFacts(
            App.IsApiRunning,
            config.ApiPort,
            config.ApiBindAddress,
            sshdRunning,
            accountPresent,
            keysReady,
            agentPresent,
            hooksComplete,
            databaseWritable,
            userCount,
            adminCount,
            repositoryCount);

        ServerAddressBox.Text = $"{primary}:{config.ApiPort}";
        UserNameBox.Text = adminNames.Count == 0
            ? "（服务器还没有启用的管理员，请先到“用户”页创建）"
            : string.Join(" 或 ", adminNames);
        AddressList.ItemsSource = addresses.Count == 0
            ? new[] { $"{machine}:{config.ApiPort}（未检测到局域网网卡）" }
            : addresses.Select(x => $"{x}:{config.ApiPort}").ToArray();

        CloneUrlBox.Text = sampleRepository is null
            ? $"ssh://{config.SshUser}@{primary}:{config.SshPort}/<仓库名>.git"
            : $"ssh://{config.SshUser}@{primary}:{config.SshPort}/{sampleRepository}.git";

        var checks = ClientGuideBuilder.BuildChecks(facts);
        CheckGrid.ItemsSource = checks;
        var ready = checks.Count(x => x.Ready);
        CheckSummaryText.Text = ready == checks.Count
            ? $"检查项 {ready}/{checks.Count} 全部就绪，可以让同事登录了。"
            : $"检查项 {ready}/{checks.Count} 就绪，还有 {checks.Count - ready} 项需要处理（见下方“怎么处理”）。";

        StepsText.Text = BuildSteps(machine, primary, config.ApiPort, config.SshPort, config.SshUser, repositoryCount);

        _handout = ClientGuideBuilder.BuildHandout(
            machine,
            primary,
            config.ApiPort,
            config.SshPort,
            config.SshUser,
            adminNames,
            sampleRepository);
        HandoutBox.Text = _handout;

        StatusText.Text = warning;
    }

    /// <summary>部署顺序说明。</summary>
    private static string BuildSteps(
        string machine,
        string primary,
        int apiPort,
        int sshPort,
        string sshUser,
        int repositoryCount)
    {
        var lines = new List<string>
        {
            $"① 服务器端：网卡地址 {primary}（计算机名 {machine}）；确认主窗口右上角显示“API：运行中”。",
            $"② 服务器端：“设置”页核对 API 端口 {apiPort}、SSH 端口 {sshPort}、SSH 账户 {sshUser}；改过端口需要重启程序。",
            "③ 服务器端：“用户”页创建同事账号（或让他们用已有账号）；新账号首次登录会被要求改密。",
            repositoryCount > 0
                ? $"④ 服务器端：“仓库”页已有 {repositoryCount} 个仓库；新仓库记得把同事加为成员，否则他们登录后看不到。"
                : "④ 服务器端：“仓库”页创建仓库，并把同事加为成员，否则他们登录后看不到任何仓库。",
            "⑤ 客户端：运行安装程序时选择“仅客户端”，不需要另外装 Git、.NET 或 OpenSSH。",
            $"⑥ 客户端：登录页服务器地址填 {primary}:{apiPort}，用户名密码用第③步的账号。",
            "⑦ 客户端：登录后 Studio 自动生成本机 SSH 密钥并上传公钥；随后在仓库列表里复制克隆地址即可。",
            "⑧ 连不上时：先看本页“部署检查清单”，再确认防火墙放行了 API 端口与 SSH 端口（仅局域网）。",
        };
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>复制服务器地址。</summary>
    private void CopyAddress_Click(object sender, RoutedEventArgs e)
    {
        Copy(ServerAddressBox.Text, "服务器地址已复制：" + ServerAddressBox.Text);
    }

    /// <summary>复制克隆地址。</summary>
    private void CopyCloneUrl_Click(object sender, RoutedEventArgs e)
    {
        Copy(CloneUrlBox.Text, "克隆地址已复制：" + CloneUrlBox.Text);
    }

    /// <summary>复制整段接入说明。</summary>
    private void CopyHandout_Click(object sender, RoutedEventArgs e)
    {
        Copy(_handout, "接入说明已复制，可直接发给同事。");
    }

    /// <summary>刷新按钮。</summary>
    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAsync();
    }

    /// <summary>写剪贴板并回显结果。</summary>
    private void Copy(string text, string success)
    {
        try
        {
            Clipboard.SetText(text);
            StatusText.Text = success;
        }
        catch (Exception ex)
        {
            StatusText.Text = "复制失败：" + ex.Message;
        }
    }
}
