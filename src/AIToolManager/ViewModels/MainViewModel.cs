using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using AIToolManager.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.Models;
using Core.Accounts.Switching;
using Core.Common.Config;
using Core.Common.Discovery;
using Core.Enhancement;
using Core.Proxy.Controller;

namespace AIToolManager.App.ViewModels;

public sealed class QuickLaunchSidebarItemVm
{
    public string Id { get; init; } = "";
    public string BrandName { get; init; } = "";
    public string Label { get; init; } = "";
    public string? ExecutablePath { get; init; }
    public bool IsCli { get; init; }
    public bool EnableProxyGuard { get; init; } = true;
    public string? ExtraArguments { get; init; }
    public string? BuiltinTargetKey { get; init; }
    public bool IsAvailable { get; init; }
    public string Tooltip { get; init; } = "";
}

public sealed class QuickLaunchSidebarBrandVm
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public Brush AccentBrush { get; init; } = Brushes.MediumSlateBlue;
    public int ColumnsCount { get; init; } = 2;
    public IReadOnlyList<QuickLaunchSidebarItemVm> Items { get; init; } = Array.Empty<QuickLaunchSidebarItemVm>();
}

public sealed class CommandPaletteItemVm
{
    public string Id { get; init; } = "";
    public string Title { get; init; } = "";
    public string Category { get; init; } = "";
    public string Shortcut { get; init; } = "";
    public string Keywords { get; init; } = "";
    public Action Execute { get; init; } = () => { };
}

public partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly Action<ProxyState>? _proxyStateHandler;
    private readonly Action<string>? _proxyHealthHandler;
    private readonly Action<EnhancementStatus>? _enhancementStatusHandler;
    private readonly ConcurrentDictionary<string, bool> _customPathExistsCache = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;

    public DashboardViewModel Dashboard { get; }
    public AccountsViewModel Accounts { get; }
    public ProxyViewModel ProxyVm { get; }
    public ConnectionsViewModel Connections { get; }
    public EnhancementViewModel Enhancement { get; }
    public PricingViewModel Pricing { get; }
    public LogsViewModel Logs { get; }
    public SettingsViewModel Settings { get; }

    [ObservableProperty]
    private ObservableObject _currentView;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDashboardPage))]
    [NotifyPropertyChangedFor(nameof(IsAccountsPage))]
    [NotifyPropertyChangedFor(nameof(IsProxyPage))]
    [NotifyPropertyChangedFor(nameof(IsConnectionsPage))]
    [NotifyPropertyChangedFor(nameof(IsEnhancementPage))]
    [NotifyPropertyChangedFor(nameof(IsPricingPage))]
    [NotifyPropertyChangedFor(nameof(IsLogsPage))]
    [NotifyPropertyChangedFor(nameof(IsSettingsPage))]
    [NotifyPropertyChangedFor(nameof(CurrentPageTitle))]
    private string _currentPageKey = "dashboard";

    public string CurrentPageTitle => CurrentPageKey switch
    {
        "accounts" => "账号管理",
        "proxy" => "进程代理",
        "connections" => "连接监控",
        "enhancement" => "Antigravity 增强",
        "pricing" => "用量与费用",
        "logs" => "运行日志",
        "settings" => "系统设置",
        _ => "仪表盘",
    };

    [ObservableProperty]
    private bool _isProxyRunning;

    [ObservableProperty]
    private bool _isProxyReconnecting;

    [ObservableProperty]
    private string _proxySidebarStatusText = "已停止";

    [ObservableProperty]
    private string _proxyHealthTooltip = "进程代理未启动";

    // 侧边栏「Antigravity 增强」实时状态指示灯（绿=已连接 / 黄=等待调试端口 / 红=不兼容或初始化失败）
    [ObservableProperty] private bool _isEnhancementConnected;
    [ObservableProperty] private bool _isEnhancementWarning;
    [ObservableProperty] private bool _isEnhancementError;
    [ObservableProperty] private string _enhancementSidebarTooltip = "Antigravity 增强未启动";

    [ObservableProperty]
    private int _accountCount;

    public string AppVersionText { get; } = BuildAppVersionText();
    public string AppVersionShort { get; } = BuildAppVersionShort();

    private static string BuildAppVersionText()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        if (ver is null) return "v1.1.0  ·  Windows x64";
        string text = ver.Revision > 0
            ? $"v{ver.Major}.{ver.Minor}.{ver.Build}.{ver.Revision}"
            : $"v{ver.Major}.{ver.Minor}.{ver.Build}";
        return $"{text}  ·  Windows x64";
    }

    private static string BuildAppVersionShort()
    {
        var ver = Assembly.GetExecutingAssembly().GetName().Version;
        if (ver is null) return "v1.1.0";
        return ver.Revision > 0
            ? $"v{ver.Major}.{ver.Minor}.{ver.Build}.{ver.Revision}"
            : $"v{ver.Major}.{ver.Minor}.{ver.Build}";
    }

    // 专业工作台可折叠次级抽屉 + 抽屉模式 + 抽屉内筛选 + Ctrl+K 快捷命令面板
    [ObservableProperty] private bool _isDrawerExpanded = true;
    [ObservableProperty] private string _drawerSearchText = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDrawerNavTab))]
    [NotifyPropertyChangedFor(nameof(IsDrawerLaunchTab))]
    private string _drawerSection = "all"; // all | nav | launch

    public bool IsDrawerNavTab => DrawerSection is "all" or "nav";
    public bool IsDrawerLaunchTab => DrawerSection is "all" or "launch";

    [ObservableProperty] private bool _isCommandPaletteOpen;
    [ObservableProperty] private string _commandPaletteQuery = "";
    public ObservableCollection<CommandPaletteItemVm> FilteredPaletteCommands { get; } = new();
    private List<CommandPaletteItemVm> _allPaletteCommands = new();

    partial void OnDrawerSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasDrawerSearchText));
        NotifyDrawerFilterChanged();
    }

    public bool HasDrawerSearchText => !string.IsNullOrWhiteSpace(DrawerSearchText);
    public bool ShowDrawerNavDashboard => MatchesDrawerNav("仪表盘 dashboard overview 首页 总览");
    public bool ShowDrawerNavAccounts => MatchesDrawerNav("账号管理 accounts antigravity codex 切号 配额");
    public bool ShowDrawerNavProxy => MatchesDrawerNav("进程代理 proxy socks5 http dns netfilter");
    public bool ShowDrawerNavConnections => MatchesDrawerNav("连接监控 connections 流量 出口 节点");
    public bool ShowDrawerNavEnhancement => MatchesDrawerNav("antigravity 增强 enhancement 汉化 流光 速度");
    public bool ShowDrawerNavPricing => MatchesDrawerNav("用量与费用 pricing usage token 统计 账单");
    public bool ShowDrawerNavLogs => MatchesDrawerNav("运行日志 logs 调试 输出");
    public bool ShowDrawerNavSettings => MatchesDrawerNav("系统设置 settings 主题 aitool 同步 令牌");

    private bool MatchesDrawerNav(string haystack)
    {
        if (string.IsNullOrWhiteSpace(DrawerSearchText)) return true;
        return haystack.Contains(DrawerSearchText.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private void NotifyDrawerFilterChanged()
    {
        OnPropertyChanged(nameof(ShowDrawerNavDashboard));
        OnPropertyChanged(nameof(ShowDrawerNavAccounts));
        OnPropertyChanged(nameof(ShowDrawerNavProxy));
        OnPropertyChanged(nameof(ShowDrawerNavConnections));
        OnPropertyChanged(nameof(ShowDrawerNavEnhancement));
        OnPropertyChanged(nameof(ShowDrawerNavPricing));
        OnPropertyChanged(nameof(ShowDrawerNavLogs));
        OnPropertyChanged(nameof(ShowDrawerNavSettings));
    }

    [RelayCommand]
    private void ToggleDrawer() => IsDrawerExpanded = !IsDrawerExpanded;

    [RelayCommand]
    private void SetDrawerSection(string section)
    {
        DrawerSection = section is "nav" or "launch" ? section : "all";
    }

    [RelayCommand]
    public void OpenCommandPalette()
    {
        RebuildCommandPalette();
        CommandPaletteQuery = "";
        RefreshCommandPaletteFilter();
        IsCommandPaletteOpen = true;
    }

    [RelayCommand]
    public void CloseCommandPalette() => IsCommandPaletteOpen = false;

    partial void OnCommandPaletteQueryChanged(string value) => RefreshCommandPaletteFilter();

    [RelayCommand]
    public void ExecutePaletteCommand(CommandPaletteItemVm? item)
    {
        if (item is null) return;
        IsCommandPaletteOpen = false;
        item.Execute();
    }

    private void RebuildCommandPalette()
    {
        var items = new List<CommandPaletteItemVm>
        {
            new() { Id = "nav-dashboard", Title = "切换到：仪表盘", Category = "导航", Shortcut = "Alt+1", Keywords = "dashboard 首页 总览", Execute = () => Navigate("dashboard") },
            new() { Id = "nav-accounts", Title = "切换到：账号管理", Category = "导航", Shortcut = "Alt+2", Keywords = "accounts 切号 antigravity codex", Execute = () => Navigate("accounts") },
            new() { Id = "nav-warmup", Title = "切换到：账号定时唤醒（额度预热）", Category = "导航", Shortcut = "", Keywords = "warmup schedule 定时 唤醒 预热 agy cli", Execute = () => { Navigate("accounts"); _ = Accounts.SwitchProviderTabCommand.ExecuteAsync("warmup"); } },
            new() { Id = "nav-proxy", Title = "切换到：进程代理", Category = "导航", Shortcut = "Alt+3", Keywords = "proxy 代理 驱动 socks5", Execute = () => Navigate("proxy") },
            new() { Id = "nav-connections", Title = "切换到：连接监控", Category = "导航", Shortcut = "Alt+4", Keywords = "connections 出口 流量", Execute = () => Navigate("connections") },
            new() { Id = "nav-enhancement", Title = "切换到：Antigravity 增强", Category = "导航", Shortcut = "Alt+5", Keywords = "enhancement 汉化 流光", Execute = () => Navigate("enhancement") },
            new() { Id = "nav-pricing", Title = "切换到：用量与费用", Category = "导航", Shortcut = "Alt+6", Keywords = "pricing usage 费用 会话", Execute = () => Navigate("pricing") },
            new() { Id = "nav-logs", Title = "切换到：运行日志", Category = "导航", Shortcut = "Alt+7", Keywords = "logs 日志", Execute = () => Navigate("logs") },
            new() { Id = "nav-settings", Title = "切换到：系统设置", Category = "导航", Shortcut = "Alt+8", Keywords = "settings 设置 同步 主题", Execute = () => Navigate("settings") },
            new() { Id = "act-tool-updates", Title = "检查 AI 工具安装与版本升级", Category = "工具", Shortcut = "", Keywords = "update upgrade install 工具 升级 更新 安装 agy codex claude gemini opencode", Execute = () => { Navigate("settings"); _ = Settings.ToolUpdates.CheckAllCommand.ExecuteAsync(null); } },
            new() { Id = "act-theme", Title = IsDarkTheme ? "切换外观：纯净空气浅色模式" : "切换外观：曜石深色模式", Category = "外观", Shortcut = "Ctrl+Shift+T", Keywords = "theme dark light 主题 深色 浅色", Execute = ToggleTheme },
            new() { Id = "act-drawer", Title = IsDrawerExpanded ? "折叠次级导航抽屉" : "展开次级导航抽屉", Category = "布局", Shortcut = "Ctrl+B", Keywords = "sidebar drawer 侧栏 抽屉 布局", Execute = ToggleDrawer },
            new() { Id = "act-proxy", Title = IsProxyRunning ? "停止进程透明代理" : "启动进程透明代理", Category = "代理", Shortcut = "", Keywords = "proxy start stop 代理 开关", Execute = () => _ = ProxyVm.ToggleAsync() },
            new() { Id = "act-refresh", Title = Accounts.IsAiToolSyncEnabled ? "同步 AI-Tool 云端账号与配额" : "刷新全部账号配额", Category = "账号", Shortcut = "", Keywords = "refresh quota aitool 刷新 配额 同步", Execute = () => _ = Dashboard.RefreshAllQuotasCommand.ExecuteAsync(null) },
        };

        foreach (var brand in QuickLaunchBrands)
        {
            foreach (var it in brand.Items)
            {
                if (!it.IsAvailable) continue;
                var captured = it;
                items.Add(new CommandPaletteItemVm
                {
                    Id = $"launch-{captured.Id}",
                    Title = $"快速启动：{brand.Name} · {captured.Label}",
                    Category = "启动",
                    Shortcut = "",
                    Keywords = $"launch open {brand.Name} {captured.Label}",
                    Execute = () => _ = LaunchQuickItemAsync(captured),
                });
            }
        }
        _allPaletteCommands = items;
    }

    private void RefreshCommandPaletteFilter()
    {
        string q = CommandPaletteQuery?.Trim() ?? "";
        FilteredPaletteCommands.Clear();
        foreach (var item in _allPaletteCommands)
        {
            if (string.IsNullOrEmpty(q)
                || item.Title.Contains(q, StringComparison.OrdinalIgnoreCase)
                || item.Category.Contains(q, StringComparison.OrdinalIgnoreCase)
                || item.Keywords.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                FilteredPaletteCommands.Add(item);
            }
        }
    }

    // 侧边栏常驻「当前激活账号」胶囊（任何页面一眼确认当前登录的是哪个账号）
    [ObservableProperty] private bool _hasActiveAccount;
    [ObservableProperty] private string _activeAccountName = "未识别当前账号";
    [ObservableProperty] private string _activeAccountEmail = "点击前往账号管理切号";
    [ObservableProperty] private string _activeAccountTier = "";
    [ObservableProperty] private string _activeAccountClients = "";
    [ObservableProperty] private string _activeAccountTooltip = "尚未识别到当前客户端登录账号";

    // 左侧边栏多 AI 快速启动（未安装置灰禁用，点击前检查进程代理状态并自动强接管代理出口）
    [ObservableProperty] private bool _isClassicInstalled;
    [ObservableProperty] private bool _isIdeInstalled;
    [ObservableProperty] private bool _isAgyInstalled;
    [ObservableProperty] private string? _classicExePath;
    [ObservableProperty] private string? _ideExePath;
    [ObservableProperty] private string? _agyExePath;
    [ObservableProperty] private string _classicLaunchTooltip = "本机未安装 Antigravity Desktop";
    [ObservableProperty] private string _ideLaunchTooltip = "本机未安装 Antigravity IDE";
    [ObservableProperty] private string _agyLaunchTooltip = "本机未安装 agy CLI";

    [ObservableProperty] private bool _isCodexDesktopInstalled;
    [ObservableProperty] private bool _isCodexCliInstalled;
    [ObservableProperty] private string? _codexDesktopExePath;
    [ObservableProperty] private string? _codexCliExePath;
    [ObservableProperty] private string _codexDesktopLaunchTooltip = "本机未安装 Codex Desktop";
    [ObservableProperty] private string _codexCliLaunchTooltip = "本机未安装 Codex CLI";

    /// <summary>左侧边栏「快速启动」统一大卡片内的动态品牌小卡片列表（由 config.json 驱动，支持增删改与自动发现）。</summary>
    public ObservableCollection<QuickLaunchSidebarBrandVm> QuickLaunchBrands { get; } = new();

    public event Action<string>? Toast;

    public bool IsDashboardPage => CurrentPageKey == "dashboard";
    public bool IsAccountsPage => CurrentPageKey == "accounts";
    public bool IsProxyPage => CurrentPageKey == "proxy";
    public bool IsConnectionsPage => CurrentPageKey == "connections";
    public bool IsEnhancementPage => CurrentPageKey == "enhancement";
    public bool IsPricingPage => CurrentPageKey == "pricing";
    public bool IsLogsPage => CurrentPageKey == "logs";
    public bool IsSettingsPage => CurrentPageKey == "settings";

    public bool IsDarkTheme => !string.Equals(AppServices.Config?.Theme, "light", StringComparison.OrdinalIgnoreCase);
    public string ThemeToggleLabel => IsDarkTheme ? "浅色模式" : "深色模式";

    public MainViewModel(
        DashboardViewModel dashboard,
        AccountsViewModel accounts,
        ProxyViewModel proxy,
        ConnectionsViewModel connections,
        EnhancementViewModel enhancement,
        PricingViewModel pricing,
        LogsViewModel logs,
        SettingsViewModel settings)
    {
        Dashboard = dashboard;
        Accounts = accounts;
        ProxyVm = proxy;
        Connections = connections;
        Enhancement = enhancement;
        Pricing = pricing;
        Logs = logs;
        Settings = settings;
        _currentView = dashboard;

        Dashboard.NavigateRequested += Navigate;
        Dashboard.ProxyToggleRequested += () => _ = ProxyVm.ToggleAsync();
        ProxyVm.TransitionStateRequested += state =>
        {
            ApplyProxyState(state);
            Dashboard.UpdateProxyState(state);
        };
        Dashboard.LaunchClientRequested += LaunchClientByTargetAsync;
        Dashboard.ActiveAccountDetected += UpdateActiveAccount;
        Accounts.ActiveAccountDetected += UpdateActiveAccount;
        ProxyVm.TargetsConfigChanged += () => Dashboard.RefreshProxySummary();
        Connections.StartProxyHandler = () => ProxyVm.StartAsync();
        Connections.EnsureProxyTargetEnabledHandler = key => ProxyVm.EnsureTargetEnabledForLaunchAsync(key);
        Accounts.Warmup.StartProxyHandler = () => ProxyVm.StartAsync();
        Dashboard.CloudGoogleAccountsProvider = () => Accounts.GoogleCloud.Accounts.Select(r => r.Model).ToList();
        Accounts.GoogleCloud.AccountsChanged += () => _ = Dashboard.RefreshAsync();
        Settings.ToolUpdates.ToolsInventoryChanged += () => _ = RefreshInstalledClientsAsync(forceRefresh: true);
        Dashboard.RemoteQuotaRefreshRequested += async () =>
        {
            var result = await Accounts.RefreshAllSilentlyAsync();
            await Dashboard.RefreshAsync();
            return result;
        };
        Dashboard.CloudAccountsRefreshRequested += async () =>
        {
            await Accounts.RefreshAiToolQuotasSilentlyAsync(forceAll: true);
            await Dashboard.RefreshAsync();
        };

        // 增强页与参考费用页不依赖进程代理的实时状态
        if (AppServices.Proxy is not null)
        {
            ApplyProxyState(AppServices.Proxy.State);
            ApplyProxyHealth(AppServices.Proxy.HealthMessage);
            _proxyStateHandler = s => Application.Current?.Dispatcher.BeginInvoke(() => ApplyProxyState(s));
            _proxyHealthHandler = m => Application.Current?.Dispatcher.BeginInvoke(() => ApplyProxyHealth(m));
            AppServices.Proxy.StateChanged += _proxyStateHandler;
            AppServices.Proxy.HealthMessageChanged += _proxyHealthHandler;
        }

        // 侧边栏增强状态指示灯：不兼容或未带调试端口启动时一眼可见
        ApplyEnhancementStatus(AppServices.EnhancementStatus);
        _enhancementStatusHandler = st => Application.Current?.Dispatcher.BeginInvoke(() => ApplyEnhancementStatus(st));
        AppServices.EnhancementStatusChanged += _enhancementStatusHandler;

        Accounts.PropertyChanged += (_, ev) =>
        {
            if (ev.PropertyName is nameof(AccountsViewModel.TotalCount) or nameof(AccountsViewModel.IsAiToolSyncEnabled))
                UpdateSidebarAccountCount();
        };
        Accounts.GoogleCloud.PropertyChanged += (_, ev) =>
        {
            if (ev.PropertyName == nameof(GoogleAiToolAccountsViewModel.TotalCount))
                UpdateSidebarAccountCount();
        };
        Accounts.Codex.PropertyChanged += (_, ev) =>
        {
            if (ev.PropertyName == nameof(CodexAccountsViewModel.TotalCount))
                UpdateSidebarAccountCount();
        };
        UpdateSidebarAccountCount();

        RebuildQuickLaunchBrands();
    }

    private void UpdateSidebarAccountCount()
    {
        AccountCount = Accounts.IsAiToolSyncEnabled
            ? Accounts.GoogleCloud.TotalCount + Accounts.Codex.TotalCount
            : Accounts.TotalCount;
    }

    private void ApplyEnhancementStatus(EnhancementStatus status)
    {
        if (AppServices.EnhancementSettings is null || AppServices.EnhancementRpc is null)
        {
            IsEnhancementConnected = false;
            IsEnhancementWarning = false;
            IsEnhancementError = true;
            EnhancementSidebarTooltip = "Antigravity 增强初始化失败，请查看运行日志";
            return;
        }
        IsEnhancementConnected = status.State == EnhancementConnectionState.Connected;
        IsEnhancementWarning = status.State is EnhancementConnectionState.MissingDebugPort or EnhancementConnectionState.WaitingForClient;
        IsEnhancementError = status.State == EnhancementConnectionState.Incompatible;
        EnhancementSidebarTooltip = status.State switch
        {
            EnhancementConnectionState.Connected => $"Antigravity 增强已连接 {status.ConnectedWindows} 个窗口（脚本 v{status.ScriptVersion}）",
            EnhancementConnectionState.Incompatible => $"Antigravity 增强与当前客户端不兼容：{status.CompatibilityError}",
            EnhancementConnectionState.WaitingForClient => "调试接口已就绪，等待 Antigravity 主窗口",
            EnhancementConnectionState.MissingDebugPort => "增强已开启，等待从本软件启动 Antigravity",
            _ => "Antigravity 增强已关闭",
        };
    }

    private void ApplyProxyState(ProxyState s)
    {
        IsProxyRunning = s == ProxyState.Started;
        IsProxyReconnecting = s == ProxyState.Reconnecting;
        ProxySidebarStatusText = s switch
        {
            ProxyState.Started => "运行中",
            ProxyState.Reconnecting => "重连中…",
            ProxyState.Starting => "启动中…",
            ProxyState.Stopping => "停止中…",
            _ => "已停止",
        };
        if (s == ProxyState.Stopped)
            ProxyHealthTooltip = "进程代理未启动";
    }

    private void ApplyProxyHealth(string message)
    {
        ProxyHealthTooltip = string.IsNullOrWhiteSpace(message)
            ? (IsProxyRunning ? "进程代理运行中" : "进程代理未启动")
            : message;
    }

    public void UpdateActiveAccount(Account? account, string clientsText)
    {
        if (account is null)
        {
            HasActiveAccount = false;
            ActiveAccountName = "未识别当前账号";
            ActiveAccountEmail = "点击前往账号管理切号";
            ActiveAccountTier = "";
            ActiveAccountClients = "";
            ActiveAccountTooltip = "尚未识别到当前客户端登录账号";
            return;
        }
        var caps = AccountCapabilityExtractor.Analyze(account);
        var tierDisplay = string.IsNullOrEmpty(caps.PlanGenerationLabel)
            ? caps.EffectiveTier
            : $"{caps.EffectiveTier} · {caps.PlanGenerationLabel}";
        HasActiveAccount = true;
        ActiveAccountName = account.DisplayName;
        ActiveAccountEmail = account.Email;
        ActiveAccountTier = tierDisplay;
        ActiveAccountClients = string.IsNullOrWhiteSpace(clientsText) ? "已生效" : clientsText;
        ActiveAccountTooltip = string.IsNullOrEmpty(caps.PlanGenerationTooltip)
            ? $"当前登录账号：{account.DisplayName} ({account.Email})\n套餐：{tierDisplay}\n已生效客户端：{ActiveAccountClients}"
            : $"当前登录账号：{account.DisplayName} ({account.Email})\n套餐：{tierDisplay}\n{caps.PlanGenerationTooltip}\n已生效客户端：{ActiveAccountClients}";
    }

    public async Task RefreshInstalledClientsAsync(bool forceRefresh = false)
    {
        if (AppServices.Config is null) return;
        var installedTask = Task.Run(() => ClientDiscoveryService.DiscoverInstalledClients(AppServices.Config, forceRefresh));
        var multiAiTask = Task.Run(() => ClientDiscoveryService.Discover(AppServices.Config, forceRefresh));
        var customPathsTask = Task.Run(() => ProbeCustomQuickLaunchPaths(AppServices.Config.QuickLaunch));
        await Task.WhenAll(installedTask, multiAiTask, customPathsTask);

        var installed = await installedTask;
        var multiAi = await multiAiTask;
        ApplyInstalledClients(installed);
        ApplyExtraAiClients(multiAi);
        Dashboard.ApplyInstalledClients(installed);
    }

    private void ProbeCustomQuickLaunchPaths(QuickLaunchConfig? ql)
    {
        if (ql?.Brands is null) return;
        foreach (var brand in ql.Brands)
        {
            if (brand.Items is null) continue;
            foreach (var it in brand.Items)
            {
                if (string.IsNullOrWhiteSpace(it.ExecutablePath)) continue;
                var trimmed = it.ExecutablePath.Trim().Trim('"');
                if (trimmed.Length == 0) continue;
                try { _customPathExistsCache[trimmed] = File.Exists(trimmed); }
                catch { _customPathExistsCache[trimmed] = false; }
            }
        }
    }

    public void ApplyExtraAiClients(ClientDiscoveryResult discovery)
    {
        var codexDesk = discovery.EffectiveCodexDesktop;
        var codexCli = discovery.EffectiveCodexCli;
        IsCodexDesktopInstalled = codexDesk.IsFound;
        IsCodexCliInstalled = codexCli.IsFound;
        CodexDesktopExePath = codexDesk.PrimaryPath;
        CodexCliExePath = codexCli.PrimaryPath;
        CodexDesktopLaunchTooltip = IsCodexDesktopInstalled
            ? $"快速启动 Codex Desktop（自动强接管代理出口）\n{CodexDesktopExePath}"
            : "本机未安装 Codex Desktop（可在「进程代理」页手动指定路径）";
        CodexCliLaunchTooltip = IsCodexCliInstalled
            ? $"快速打开 Codex CLI 终端（自动强接管代理出口）\n{CodexCliExePath}"
            : "本机未安装 Codex CLI（可在「进程代理」页手动指定路径）";

        RebuildQuickLaunchBrands();
    }

    public void RebuildQuickLaunchBrands()
    {
        var ql = AppServices.Config?.QuickLaunch ?? new QuickLaunchConfig();
        ql.EnsureInitialized();

        QuickLaunchBrands.Clear();
        foreach (var brand in ql.Brands)
        {
            if (!brand.Visible || brand.Items is null || brand.Items.Count == 0)
                continue;

            var itemVms = new List<QuickLaunchSidebarItemVm>(brand.Items.Count);
            foreach (var it in brand.Items)
            {
                var (resolvedPath, installed, defaultTip) = ResolveQuickLaunchItemPath(it);
                string tip = installed
                    ? $"快速启动 {brand.Name} {it.Label}{(it.EnableProxyGuard ? "（自动强接管代理出口）" : "")}\n{resolvedPath}"
                    : defaultTip;

                itemVms.Add(new QuickLaunchSidebarItemVm
                {
                    Id = it.Id,
                    BrandName = brand.Name,
                    Label = it.Label,
                    ExecutablePath = resolvedPath,
                    IsCli = it.IsCli,
                    EnableProxyGuard = it.EnableProxyGuard,
                    ExtraArguments = it.ExtraArguments,
                    BuiltinTargetKey = it.BuiltinTargetKey,
                    IsAvailable = installed,
                    Tooltip = tip,
                });
            }

            QuickLaunchBrands.Add(new QuickLaunchSidebarBrandVm
            {
                Id = brand.Id,
                Name = brand.Name,
                AccentBrush = ParseFrozenBrushSafe(brand.AccentColor),
                ColumnsCount = Math.Clamp(itemVms.Count, 1, 3),
                Items = itemVms,
            });
        }
    }

    public void ApplyQuickLaunchConfig(QuickLaunchConfig updated)
    {
        if (AppServices.Config is null) return;
        AppServices.Config.QuickLaunch = updated;
        AppServices.Config.QuickLaunch.EnsureInitialized();
        AppServices.SaveConfigInBackground();
        RebuildQuickLaunchBrands();
        _ = Task.Run(() =>
        {
            ProbeCustomQuickLaunchPaths(updated);
            if (Volatile.Read(ref _disposed) == 0)
                Application.Current?.Dispatcher.BeginInvoke(RebuildQuickLaunchBrands);
        });
        ProxyVm.Refresh();
        Toast?.Invoke($"快速启动配置已保存（共 {updated.Brands.Count(b => b.Visible)} 个侧栏品牌卡片）");
    }

    private (string? Path, bool IsInstalled, string UnavailableTip) ResolveQuickLaunchItemPath(QuickLaunchItemConfig item)
    {
        // 若用户显式填写了路径，优先采用缓存存在性结果，避免在 UI 线程同步调用 File.Exists 触发慢盘/网络盘阻塞
        if (!string.IsNullOrWhiteSpace(item.ExecutablePath))
        {
            var trimmed = item.ExecutablePath.Trim().Trim('"');
            if (!_customPathExistsCache.TryGetValue(trimmed, out bool exists))
            {
                exists = true;
                _ = Task.Run(() =>
                {
                    bool actual;
                    try { actual = File.Exists(trimmed); }
                    catch { actual = false; }
                    _customPathExistsCache[trimmed] = actual;
                    if (!actual && Volatile.Read(ref _disposed) == 0)
                        Application.Current?.Dispatcher.BeginInvoke(RebuildQuickLaunchBrands);
                });
            }
            return (trimmed, exists, exists ? "" : $"指定路径不存在：{trimmed}");
        }

        return (item.BuiltinTargetKey?.Trim().ToLowerInvariant()) switch
        {
            "classic" => (ClassicExePath, IsClassicInstalled, ClassicLaunchTooltip),
            "ide" => (IdeExePath, IsIdeInstalled, IdeLaunchTooltip),
            "cli" or "agy" => (AgyExePath, IsAgyInstalled, AgyLaunchTooltip),
            "codex-desktop" => (CodexDesktopExePath, IsCodexDesktopInstalled, CodexDesktopLaunchTooltip),
            "codex-cli" => (CodexCliExePath, IsCodexCliInstalled, CodexCliLaunchTooltip),
            _ => (null, false, $"尚未配置「{item.Label}」可执行文件路径，请点击右上角「管理」指定"),
        };
    }

    private static Brush ParseFrozenBrushSafe(string? hex)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex))
            {
                var b = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString(hex.Trim())!;
                b.Freeze();
                return b;
            }
        }
        catch { }
        var fallback = (SolidColorBrush)new BrushConverter().ConvertFromInvariantString("#3B82F6")!;
        fallback.Freeze();
        return fallback;
    }

    [RelayCommand]
    public async Task LaunchQuickItemAsync(QuickLaunchSidebarItemVm? item)
    {
        if (item is null) return;
        var key = item.BuiltinTargetKey?.Trim().ToLowerInvariant();
        if (key is "classic" or "ide" or "cli" or "agy" && string.IsNullOrWhiteSpace(item.ExtraArguments))
        {
            await LaunchClientAsync(key);
            return;
        }

        if (item.EnableProxyGuard && !string.IsNullOrWhiteSpace(key))
            await ProxyVm.EnsureTargetEnabledForLaunchAsync(key);

        await ClientLauncherService.LaunchClientAsync(
            displayName: $"{item.BrandName} {item.Label}".Trim(),
            exePath: item.ExecutablePath,
            isCli: item.IsCli,
            requireProxyGuard: item.EnableProxyGuard,
            startProxyAsync: () => ProxyVm.StartAsync(),
            toast: msg => Toast?.Invoke(msg),
            customExtraArguments: item.ExtraArguments);
    }

    public void ApplyInstalledClients(InstalledClientsDiscovery installed)
    {
        IsClassicInstalled = installed.Classic.IsFound;
        ClassicExePath = installed.Classic.PrimaryPath;
        ClassicLaunchTooltip = IsClassicInstalled
            ? $"快速启动 Antigravity Desktop\n{ClassicExePath}"
            : "本机未安装 Antigravity Desktop（不可用）";

        IsIdeInstalled = installed.Ide.IsFound;
        IdeExePath = installed.Ide.PrimaryPath;
        IdeLaunchTooltip = IsIdeInstalled
            ? $"快速启动 Antigravity IDE\n{IdeExePath}"
            : "本机未安装 Antigravity IDE（不可用）";

        IsAgyInstalled = installed.Cli.IsFound;
        AgyExePath = installed.Cli.PrimaryPath;
        AgyLaunchTooltip = IsAgyInstalled
            ? $"快速打开 agy CLI 终端\n{AgyExePath}"
            : "本机未安装 agy CLI（不可用）";

        RebuildQuickLaunchBrands();
    }

    [RelayCommand]
    public async Task LaunchClientAsync(string targetKey)
    {
        var normalized = targetKey?.Trim().ToLowerInvariant() ?? "";
        switch (normalized)
        {
            case "codex":
                if (IsCodexDesktopInstalled)
                {
                    await ProxyVm.EnsureTargetEnabledForLaunchAsync("codex-desktop");
                    await LaunchExtraClientAsync("Codex Desktop", CodexDesktopExePath, isCli: false);
                }
                else
                {
                    await ProxyVm.EnsureTargetEnabledForLaunchAsync("codex-cli");
                    await LaunchExtraClientAsync("Codex CLI", CodexCliExePath, isCli: true);
                }
                return;
            case "codex-desktop":
                await ProxyVm.EnsureTargetEnabledForLaunchAsync("codex-desktop");
                await LaunchExtraClientAsync("Codex Desktop", CodexDesktopExePath, isCli: false);
                return;
            case "codex-cli":
                await ProxyVm.EnsureTargetEnabledForLaunchAsync("codex-cli");
                await LaunchExtraClientAsync("Codex CLI", CodexCliExePath, isCli: true);
                return;
        }

        var (target, exePath) = normalized switch
        {
            "ide" => (SwitchTarget.Ide, IdeExePath),
            "agy" or "cli" => (SwitchTarget.Agy, AgyExePath),
            _ => (SwitchTarget.Classic, ClassicExePath),
        };
        await ProxyVm.EnsureTargetEnabledForLaunchAsync(normalized is "ide" or "agy" or "cli" ? normalized : "classic");
        await LaunchClientByTargetAsync(target, exePath);
    }

    private Task LaunchExtraClientAsync(string displayName, string? exePath, bool isCli)
        => ClientLauncherService.LaunchClientAsync(
            displayName,
            exePath,
            isCli,
            requireProxyGuard: true,
            startProxyAsync: () => ProxyVm.StartAsync(),
            toast: msg => Toast?.Invoke(msg));

    private Task LaunchClientByTargetAsync(SwitchTarget target, string? exePath)
        => ClientLauncherService.LaunchAsync(
            target,
            exePath,
            startProxyAsync: () => ProxyVm.StartAsync(),
            toast: msg => Toast?.Invoke(msg));

    private readonly SemaphoreSlim _autoSwitchGate = new(1, 1);
    private DateTimeOffset? _lastAutoSwitchUtc;

    /// <summary>
    /// 在后台刷额完成后评估是否触发 Antigravity 低额度自动切号：
    /// 严格遵守独占防封号红线——AI-Tool 模式下强制 exclusiveDesktop=true、forceTakeover=false，
    /// 绝不抢占他机使用中的账号（遇 409 lease_conflict 自动跳过顺延下一候选）。
    /// </summary>
    public async Task<bool> EvaluateAndRunAutoSwitchAsync(CancellationToken ct = default)
    {
        var cfg = AppServices.Config?.AutoSwitch;
        if (cfg is null || !cfg.Enabled) return false;
        cfg.EnsureNormalized();

        if (!await _autoSwitchGate.WaitAsync(0, ct).ConfigureAwait(false))
            return false;

        try
        {
            var sync = AppServices.Config?.AiToolSync;
            if (sync?.Enabled == true)
            {
                string? token = Core.Accounts.AiToolSync.SyncTokenProtector.Unprotect(sync.ProtectedSyncToken);
                if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(sync.BaseUrl))
                    return false;

                var snapDispatcher = Application.Current?.Dispatcher;
                var cloudRows = snapDispatcher is not null && !snapDispatcher.CheckAccess()
                    ? await snapDispatcher.InvokeAsync(() => Accounts.GoogleCloud.Accounts.ToList()).Task.ConfigureAwait(false)
                    : Accounts.GoogleCloud.Accounts.ToList();
                if (cloudRows.Count < 2) return false;

                string? currentId = sync.CurrentGoogleAiToolAccountId;
                var currentRow = !string.IsNullOrWhiteSpace(currentId)
                    ? cloudRows.FirstOrDefault(r => string.Equals(r.Id, currentId, StringComparison.OrdinalIgnoreCase))
                    : (!string.IsNullOrWhiteSpace(sync.CurrentGoogleEmail)
                        ? cloudRows.FirstOrDefault(r => string.Equals(r.Email, sync.CurrentGoogleEmail, StringComparison.OrdinalIgnoreCase))
                        : null);
                if (currentRow is null) return false;

                var (cur5h, curWk, _) = Core.Accounts.AiToolSync.SyncGoogleAccountProjector.ExtractRemainingPcts(currentRow.Model);
                var (shouldSwitch, reason) = Core.Accounts.Switching.AutoSwitchPolicyEvaluator.EvaluateTrigger(
                    cur5h, curWk, cfg, _lastAutoSwitchUtc, DateTimeOffset.UtcNow);
                if (!shouldSwitch) return false;

                var candidates = cloudRows.Select(r =>
                {
                    var (g5, gw, cl) = Core.Accounts.AiToolSync.SyncGoogleAccountProjector.ExtractRemainingPcts(r.Model);
                    return new Core.Accounts.Switching.AutoSwitchCandidate(
                        r.Id, r.DisplayName, r.Email, r.PlanBadge,
                        IsAiToolManaged: true,
                        IsProxyActiveInAiTool: r.Model.IsEnabled,
                        IsLeasedByOtherDevice: Core.Accounts.AiToolSync.AiToolSyncClient.IsLeaseHeldByOtherDevice(r.Model.ActiveLease, sync.DeviceId, sync.ClientId),
                        IsHealthy: !r.Model.DisabledByUpstream && !r.Model.RequiresReauth && !r.Model.IsQuotaCooling,
                        Gemini5hPct: g5,
                        GeminiWeeklyPct: gw,
                        ClaudePct: cl);
                });

                var ranked = Core.Accounts.Switching.AutoSwitchPolicyEvaluator.RankSafeCandidates(
                    currentRow.Id, candidates, cur5h, curWk, cfg);
                if (ranked.Count == 0)
                {
                    Core.Common.Logging.AppLog.Info($"[auto-switch] {reason}，但暂无满足独占与余量条件的安全候选账号");
                    return false;
                }

                string deviceId = sync.EnsureDeviceId();
                string deviceName = sync.EffectiveDeviceName;

                foreach (var cand in ranked.Take(3))
                {
                    var targetDto = cloudRows.First(r => string.Equals(r.Id, cand.Id, StringComparison.OrdinalIgnoreCase)).Model;
                    Core.Accounts.AiToolSync.SyncGoogleLeaseDto lease;
                    try
                    {
                        lease = await AppServices.AiToolSyncClient.LeaseGoogleCredentialAsync(
                            sync.BaseUrl, token, sync.ClientId, cand.Id,
                            forceRefresh: false,
                            exclusiveDesktop: true,
                            deviceId: deviceId,
                            deviceName: deviceName,
                            forceTakeover: false,
                            leasePurpose: "desktop",
                            ct: ct).ConfigureAwait(false);
                    }
                    catch (Core.Accounts.AiToolSync.AiToolSyncException ex) when (string.Equals(ex.ErrorCode, "lease_conflict", StringComparison.OrdinalIgnoreCase))
                    {
                        Core.Common.Logging.AppLog.Info($"[auto-switch] 候选 {cand.DisplayName} 已被其他设备占用（409 冲突），跳过并尝试下一候选");
                        continue;
                    }

                    var swResult = await AppServices.GoogleAiToolSwitcher.ApplyLeaseAsync(
                        lease, AppServices.AccountStore, AppServices.SwitchService, AppServices.Config!,
                        ct: ct,
                        liveWindows: targetDto.Windows,
                        lastQuotaCheckedAt: targetDto.LastQuotaCheckedAt).ConfigureAwait(false);

                    if (!swResult.Success)
                    {
                        Core.Common.Logging.AppLog.Warn($"[auto-switch] 切换至 {cand.DisplayName} 失败：{swResult.Message}");
                        return false;
                    }

                    _lastAutoSwitchUtc = DateTimeOffset.UtcNow;
                    AppServices.RecordSwitchedAccountForEnhancement(lease.Email);
                    AppServices.SaveConfigInBackground();

                    string toastMsg = $"已自动切号（{reason}）：{currentRow.DisplayName} → {cand.DisplayName}（5H {cand.Gemini5hPct}% / 周 {cand.GeminiWeeklyPct}%）";
                    Core.Common.Logging.AppLog.Info($"[auto-switch] {toastMsg}");
                    var dispatcher = Application.Current?.Dispatcher;
                    if (dispatcher is not null && !dispatcher.HasShutdownStarted)
                    {
                        await dispatcher.InvokeAsync(async () =>
                        {
                            await Accounts.GoogleCloud.LoadFromAiToolAsync();
                            await Dashboard.RefreshAsync();
                            Toast?.Invoke(toastMsg);
                        }).Task.Unwrap().ConfigureAwait(false);
                    }
                    return true;
                }

                return false;
            }

            // 本地独立模式自动切号
            var localAll = await Task.Run(() => AppServices.AccountStore.ListAll(), ct).ConfigureAwait(false);
            if (localAll.Count < 2) return false;

            var (_, classicId, ideId, agyId) = await AppServices.SwitchService.DetectClientStatesAsync().ConfigureAwait(false);
            string? activeLocalId = classicId ?? ideId ?? agyId;
            if (string.IsNullOrWhiteSpace(activeLocalId)) return false;

            var activeAcc = localAll.FirstOrDefault(a => string.Equals(a.Id, activeLocalId, StringComparison.OrdinalIgnoreCase));
            if (activeAcc is null) return false;

            var activeVm = new AccountRowVm(activeAcc);
            var (localShould, localReason) = Core.Accounts.Switching.AutoSwitchPolicyEvaluator.EvaluateTrigger(
                activeVm.Gemini5hPct, activeVm.GeminiWeeklyPct, cfg, _lastAutoSwitchUtc, DateTimeOffset.UtcNow);
            if (!localShould) return false;

            var localCandidates = localAll.Select(a =>
            {
                var vm = new AccountRowVm(a);
                return new Core.Accounts.Switching.AutoSwitchCandidate(
                    a.Id, a.DisplayName, a.Email, vm.Tier,
                    IsAiToolManaged: false,
                    IsProxyActiveInAiTool: false,
                    IsLeasedByOtherDevice: false,
                    IsHealthy: vm.StatusKind == "success",
                    Gemini5hPct: vm.Gemini5hPct,
                    GeminiWeeklyPct: vm.GeminiWeeklyPct,
                    ClaudePct: Math.Max(vm.Claude5hPct, vm.ClaudeWeeklyPct));
            });

            var bestLocal = Core.Accounts.Switching.AutoSwitchPolicyEvaluator.RankSafeCandidates(
                activeAcc.Id, localCandidates, activeVm.Gemini5hPct, activeVm.GeminiWeeklyPct, cfg).FirstOrDefault();
            if (bestLocal is null) return false;

            var targetAcc = localAll.First(a => string.Equals(a.Id, bestLocal.Id, StringComparison.OrdinalIgnoreCase));
            var localSwitchRes = await AppServices.SwitchService.SwitchAllInstalledAsync(targetAcc, ct).ConfigureAwait(false);
            if (!localSwitchRes.Success) return false;

            _lastAutoSwitchUtc = DateTimeOffset.UtcNow;
            AppServices.RecordSwitchedAccountForEnhancement(targetAcc.Email);
            string localMsg = $"已自动切号（{localReason}）：{activeAcc.DisplayName} → {targetAcc.DisplayName}（5H {bestLocal.Gemini5hPct}% / 周 {bestLocal.GeminiWeeklyPct}%）";
            Core.Common.Logging.AppLog.Info($"[auto-switch] {localMsg}");
            var ui = Application.Current?.Dispatcher;
            if (ui is not null && !ui.HasShutdownStarted)
            {
                await ui.InvokeAsync(async () =>
                {
                    await Dashboard.RefreshAsync();
                    await Accounts.RefreshAsync();
                    Toast?.Invoke(localMsg);
                }).Task.Unwrap().ConfigureAwait(false);
            }
            return true;
        }
        catch (Exception ex)
        {
            Core.Common.Logging.AppLog.Debug($"[auto-switch] 自动切号评估异常：{ex.Message}");
            return false;
        }
        finally
        {
            _autoSwitchGate.Release();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Accounts.Dispose();
        Connections.Dispose();
        Enhancement.Dispose();
        Settings.ToolUpdates.Dispose();
        if (_enhancementStatusHandler is not null)
            AppServices.EnhancementStatusChanged -= _enhancementStatusHandler;
        if (AppServices.Proxy is not null)
        {
            if (_proxyStateHandler is not null) AppServices.Proxy.StateChanged -= _proxyStateHandler;
            if (_proxyHealthHandler is not null) AppServices.Proxy.HealthMessageChanged -= _proxyHealthHandler;
        }
    }

    [RelayCommand]
    public void Navigate(string page)
    {
        var key = page?.ToLowerInvariant() switch
        {
            "accounts" => "accounts",
            "proxy" => "proxy",
            "connections" => "connections",
            "enhancement" => "enhancement",
            "pricing" => "pricing",
            "logs" => "logs",
            "settings" => "settings",
            _ => "dashboard",
        };
        if (string.Equals(CurrentPageKey, key, StringComparison.Ordinal) && CurrentView is not null)
            return;

        CurrentPageKey = key;
        CurrentView = key switch
        {
            "accounts" => Accounts,
            "proxy" => ProxyVm,
            "connections" => Connections,
            "enhancement" => Enhancement,
            "pricing" => Pricing,
            "logs" => Logs,
            "settings" => Settings,
            _ => Dashboard,
        };

        Connections.SetActive(CurrentView is ConnectionsViewModel);
        if (CurrentView is DashboardViewModel) _ = Dashboard.RefreshAsync();
        if (CurrentView is AccountsViewModel) _ = Accounts.RefreshAsync();
        if (CurrentView is ProxyViewModel) ProxyVm.Refresh();
        if (CurrentView is PricingViewModel) Pricing.Refresh();
        if (CurrentView is SettingsViewModel) Settings.ReloadFromConfig();
    }

    [RelayCommand]
    private void ToggleTheme()
    {
        ApplyTheme(IsDarkTheme ? "Light" : "Dark");
    }

    public void ApplyTheme(string theme)
    {
        var normalized = string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
        App.ApplyThemeResource(normalized);
        AppServices.Config.Theme = normalized.ToLowerInvariant();
        AppServices.SaveConfigInBackground();

        OnPropertyChanged(nameof(IsDarkTheme));
        OnPropertyChanged(nameof(ThemeToggleLabel));
        Settings.SyncThemeFromConfig();
    }
}
