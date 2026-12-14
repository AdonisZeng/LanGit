using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace LanGit.Server.Services;

/// <summary>
/// 客户端接入指引中的一项部署检查。Ready 为 false 时界面用警示色显示 Suggestion。
/// </summary>
public sealed record GuideCheck(string Item, string Status, string Suggestion, bool Ready);

/// <summary>
/// 生成客户端接入指引所需的检查项。
/// 只描述服务器当前事实，不含数据库访问，便于首次配置向导（此刻 API 与 DI 尚未启动）复用同一套文案。
/// </summary>
public sealed record GuideFacts(
    bool ApiRunning,
    int ApiPort,
    string ApiBindAddress,
    bool SshdRunning,
    bool SshAccountPresent,
    bool SshKeysReady,
    bool AgentPresent,
    bool HooksComplete,
    bool DatabaseWritable,
    int UserCount,
    int AdminCount,
    int RepositoryCount);

/// <summary>
/// 客户端接入指引的纯函数构建器：枚举局域网地址、拼装检查项、生成可以直接转发给同事的说明文字。
/// 这里不访问数据库、不启动进程，任何界面（含首次配置向导）都能安全调用。
/// </summary>
public static class ClientGuideBuilder
{
    /// <summary>枚举本机可用的局域网 IPv4 地址，常见私有网段排在前面。</summary>
    public static IReadOnlyList<string> LanAddresses()
    {
        var found = new List<(int Rank, string Address)>();
        try
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                if (adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback
                    or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (var unicast in adapter.GetIPProperties().UnicastAddresses)
                {
                    if (unicast.Address.AddressFamily != AddressFamily.InterNetwork)
                    {
                        continue;
                    }

                    var text = unicast.Address.ToString();
                    // 169.254.x.x 是网卡未拿到 DHCP 地址时的自动地址，直连没有意义。
                    if (text.StartsWith("169.254.", StringComparison.Ordinal)
                        || text.StartsWith("127.", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    found.Add((Rank(text), text));
                }
            }
        }
        catch
        {
            // 网卡枚举失败时只保留计算机名，不阻断指引生成。
        }

        return found
            .OrderBy(x => x.Rank)
            .ThenBy(x => x.Address, StringComparer.Ordinal)
            .Select(x => x.Address)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>优先取第一个私有网段地址；没有可用网卡时退回计算机名。</summary>
    public static string PrimaryAddress(IReadOnlyList<string> addresses, string machineName)
    {
        return addresses.Count > 0 ? addresses[0] : machineName;
    }

    /// <summary>绑定地址是否只监听本机；此时别的电脑连不上。</summary>
    public static bool IsLocalOnly(string? apiBindAddress)
    {
        var bind = (apiBindAddress ?? string.Empty).Trim();
        return bind.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
               || bind.Equals("localhost", StringComparison.OrdinalIgnoreCase)
               || bind.Equals("::1", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>私有网段优先：192.168 &gt; 10 &gt; 172，其余按文本顺序。</summary>
    private static int Rank(string address)
    {
        if (address.StartsWith("192.168.", StringComparison.Ordinal))
        {
            return 0;
        }

        if (address.StartsWith("10.", StringComparison.Ordinal))
        {
            return 1;
        }

        if (address.StartsWith("172.", StringComparison.Ordinal))
        {
            return 2;
        }

        return 3;
    }

    /// <summary>按服务器实际状态生成部署检查清单。</summary>
    public static IReadOnlyList<GuideCheck> BuildChecks(GuideFacts facts)
    {
        var checks = new List<GuideCheck>();

        checks.Add(facts.ApiRunning
            ? new GuideCheck("REST API", "运行中", "客户端可以登录。", true)
            : new GuideCheck("REST API", "未运行", "点主窗口右上角“启动 / 停止 API”，或托盘菜单“启动/停止 API”。", false));

        var bind = string.IsNullOrWhiteSpace(facts.ApiBindAddress) ? "0.0.0.0" : facts.ApiBindAddress.Trim();
        checks.Add(IsLocalOnly(bind)
            ? new GuideCheck("API 绑定地址", "只监听本机", $"当前绑定 {bind}，别的电脑连不上。到“设置”页把绑定地址改为 0.0.0.0 后重启程序。", false)
            : new GuideCheck("API 绑定地址", "局域网可访问", $"当前绑定 {bind}，客户端地址写 http://<本机 IP>:{facts.ApiPort}。", true));

        checks.Add(facts.SshdRunning
            ? new GuideCheck("SSH 服务", "运行中", "克隆与推送依赖它。", true)
            : new GuideCheck("SSH 服务", "未运行", "到“设置”页点“应用 SSH 配置”创建并启动 sshd。", false));

        checks.Add(facts.SshAccountPresent
            ? new GuideCheck("SSH 专用账户", "已存在", "客户端通过它访问仓库。", true)
            : new GuideCheck("SSH 专用账户", "缺失", "到“设置”页点“应用 SSH 配置”创建专用账户与目录 ACL。", false));

        checks.Add(!facts.SshAccountPresent
            ? new GuideCheck("SSH 公钥", "账户缺失，无法校验", "先创建专用账户，再应用 SSH 配置。", false)
            : facts.SshKeysReady
                ? new GuideCheck("SSH 公钥", "已就位", "公钥文件位于 sshd 会读取的位置。", true)
                : new GuideCheck(
                    "SSH 公钥",
                    "位置不匹配",
                    "账户缺少用户配置文件注册项时，sshd 会到 C:\\Windows 下找公钥，客户端登录必然失败。"
                    + "请以管理员身份运行 Server，到“设置”页点“应用 SSH 配置”。",
                    false));

        checks.Add(facts.AgentPresent
            ? new GuideCheck("LanGit Agent", "已就位", "与 Server 同目录，推送审计由它完成。", true)
            : new GuideCheck("LanGit Agent", "缺失", "确认 LanGit.Agent.exe 与 LanGit.Server.exe 在同一目录，必要时重装服务器端组件。", false));

        checks.Add(facts.HooksComplete
            ? new GuideCheck("仓库 hooks", "完整", "推送校验不会被跳过。", true)
            : new GuideCheck("仓库 hooks", "不完整", "建仓与巡检会自动修复；仍不完整时到“仓库”页点“立即维护”。", false));

        checks.Add(facts.DatabaseWritable
            ? new GuideCheck("数据库", "可写", "用户、仓库与审计数据正常。", true)
            : new GuideCheck("数据库", "不可写", "检查 %ProgramData%\\LanGit\\data 的权限与磁盘空间，再重启程序。", false));

        checks.Add(facts.AdminCount > 0
            ? new GuideCheck("管理员账号", $"{facts.AdminCount} 个", "可以在“用户”页继续创建普通账号。", true)
            : new GuideCheck("管理员账号", "缺失", "到“用户”页创建管理员，客户端才有账号可登录。", false));

        checks.Add(facts.RepositoryCount > 0
            ? new GuideCheck("可克隆的仓库", $"{facts.RepositoryCount} 个", "客户端登录后即可看到仓库列表。", true)
            : new GuideCheck("可克隆的仓库", "暂无", "到“仓库”页创建仓库，并把同事加为成员，否则客户端登录后是空列表。", false));

        return checks;
    }

    /// <summary>生成可直接发给同事的接入说明；所有值都来自服务器当前配置。</summary>
    public static string BuildHandout(
        string machineName,
        string primaryAddress,
        int apiPort,
        int sshPort,
        string sshUser,
        IReadOnlyList<string> adminNames,
        string? sampleRepository)
    {
        var userText = adminNames.Count switch
        {
            0 => "（服务器上还没有启用的管理员，请先到“用户”页创建）",
            1 => adminNames[0],
            _ => string.Join(" 或 ", adminNames),
        };
        var repoName = string.IsNullOrWhiteSpace(sampleRepository) ? "<仓库名>" : sampleRepository;
        var lines = new List<string>
        {
            "LanGit 客户端接入信息",
            "（由服务器自动生成，可直接转发给使用 LanGit Studio 的同事）",
            "==============================================",
            string.Empty,
            "一、Studio 登录页怎么填",
            $"  服务器地址：{primaryAddress}:{apiPort}",
            $"  用户名：    {userText}",
            "  密码：      该账号的密码（服务器无法读回；忘记请在服务器“用户”页重置）",
            string.Empty,
            $"  说明：只填 IP 时客户端会自动使用默认端口 {apiPort}，也可以写 http://{primaryAddress}:{apiPort}；",
            $"        或者直接填计算机名 {machineName}。",
            $"        注意：SSH 端口 {sshPort} 不填在这里，它只出现在克隆地址中。",
            string.Empty,
            "二、登录后会自动完成的事",
            "  1. Studio 在本机生成 SSH 密钥并自动把公钥上传到服务器，不需要手工配置。",
            "  2. 客户端不需要安装 Git、.NET 运行时或 OpenSSH Client。",
            "  3. 账号被标记“需改密”时，登录后会先要求修改密码。",
            string.Empty,
            "三、克隆地址",
            $"  ssh://{sshUser}@{primaryAddress}:{sshPort}/{repoName}.git",
            "  在 Studio 的仓库列表里直接复制即可，不要用上面的“服务器地址”手工拼。",
            string.Empty,
            "四、客户端安装",
            "  Windows 10/11 x64；运行安装程序时选择“仅客户端”。",
            "  客户端配置保存在 %APPDATA%\\LanGit。",
            string.Empty,
            "五、连不上时按顺序检查",
            "  1. 服务器上 LanGit.Server 正在运行，主窗口右上角显示“API：运行中”。",
            $"  2. 服务器“设置”页的 API 绑定地址为 0.0.0.0、端口为 {apiPort}，改过端口需重启程序。",
            $"  3. Windows 防火墙放行 {apiPort}/TCP（“应用 SSH 配置”会一并创建 LanGit API 规则，仅限局域网）。",
            "  4. 客户端与服务器在同一网段，能 ping 通服务器。",
            "  5. 提示“用户名或密码错误”时，确认用的是 LanGit 账号而不是 Windows 账号，密码区分大小写。",
        };

        return string.Join(Environment.NewLine, lines);
    }
}
