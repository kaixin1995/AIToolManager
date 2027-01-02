using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.AiToolSync;
using Core.Common.Config;
using Core.Common.Logging;

namespace AIToolManager.App.ViewModels;

/// <summary>单张 AI-Tool 托管 Antigravity (Google) 账号卡片视图模型。</summary>
public sealed class GoogleAiToolAccountRowVm : ObservableObject
{
    public SyncGoogleAccountDto Model { get; }
    public bool IsCurrentAccount { get; }
    public bool IsLeasedByOtherDevice { get; }
    public bool IsLeasedByCurrentDevice { get; }

    public GoogleAiToolAccountRowVm(
        SyncGoogleAccountDto model,
        bool isCurrent,
        string? localDeviceId = null,
        string? localClientId = null)
    {
        Model = model;
        IsCurrentAccount = isCurrent;
        IsLeasedByOtherDevice = AiToolSyncClient.IsLeaseHeldByOtherDevice(model.ActiveLease, localDeviceId, localClientId);
        IsLeasedByCurrentDevice = AiToolSyncClient.IsLeaseHeldByCurrentDevice(model.ActiveLease, localDeviceId, localClientId);
    }

    public string Id => Model.Id;
    public string DisplayName => string.IsNullOrWhiteSpace(Model.DisplayName) ? (Model.Email ?? Model.Id) : Model.DisplayName;
    public string Email => Model.Email ?? "";

    public string PlanBadge => string.IsNullOrWhiteSpace(Model.SubscriptionTier)
        ? "ANTIGRAVITY"
        : Model.SubscriptionTier.Trim().ToUpperInvariant();

    public string PlanColor => PlanBadge switch
    {
        "ULTRA" => "#7C3AED",
        "PRO" => "#0284C7",
        "ENTERPRISE" => "#D97706",
        _ => "#64748B",
    };

    public string PlanBgColor => PlanBadge switch
    {
        "ULTRA" => "#1A7C3AED",
        "PRO" => "#1A0284C7",
        "ENTERPRISE" => "#1AD97706",
        _ => "#1A64748B",
    };

    public string Status => Model.DisabledByUpstream ? "上游封禁"
        : Model.RequiresReauth ? "需重授权"
        : Model.IsQuotaCooling ? "额度冷却"
        : "正常";

    public string StatusKind => Model.DisabledByUpstream || Model.RequiresReauth ? "error"
        : Model.IsQuotaCooling ? "warning"
        : "success";

    // 防双开风控标识：真实区分「他机使用中 / 代理池运行中 / 本机桌面独占 / 空闲·代理已停」，杜绝全部误标「桌面独占」
    public bool ShowIsolationBadge => !Model.DisabledByUpstream && !Model.RequiresReauth;
    public bool IsProxyActiveInAiTool => Model.IsEnabled;
    public string IsolationKind => IsLeasedByOtherDevice ? "error"
        : Model.IsEnabled ? "warning"
        : (IsCurrentAccount || IsLeasedByCurrentDevice) ? "success"
        : "muted";
    public string IsolationBadgeText => IsolationKind switch
    {
        "error" => $"他机使用中 · {AiToolSyncClient.FormatLeaseHolderShort(Model.ActiveLease)}",
        "warning" => "代理池运行中",
        "success" => "桌面独占",
        _ => "空闲 · 代理已停",
    };
    public string IsolationTooltip => IsolationKind switch
    {
        "error" => $"⚠ 高风险：该账号正被其他设备占用中\n{AiToolSyncClient.FormatLeaseHolderDetails(Model.ActiveLease)}\n同一 Google 账号双机/双 IP 并发使用极易触发封号！",
        "warning" => "该账号当前在 AI-Tool 代理池启用中；若开启「桌面独占」，切号时将自动停用代理调度以防双 IP 撞车封号",
        "success" => "该账号在 AI-Tool 代理池已停用，且由本机桌面端当前独占使用，避免双端并发风控",
        _ => "该账号在 AI-Tool 代理池已停用，目前无桌面设备声明占用，可安全切换至本机（注：若服务端未升级多机租约锁，请自行确认另一台电脑未打开此号）",
    };

    public bool HasDeviceProfile => Model.HasDeviceProfile;
    public string FingerprintBadgeText => Model.HasDeviceProfile
        ? $"独立指纹 #{Model.DeviceProfileFingerprint}"
        : "待分配独立指纹";
    public string FingerprintTooltip => Model.HasDeviceProfile
        ? $"该账号已在 AI-Tool 绑定独立设备指纹（#{Model.DeviceProfileFingerprint}），每次切号直接写入专属 storage.json / serviceMachineId，绝不覆盖服务端指纹"
        : "尚未在 AI-Tool 绑定指纹；首次切号时将由 AI-Tool 自动分配并永久绑定全局唯一独立指纹";

    public bool CanSwitch => !Model.DisabledByUpstream && !Model.RequiresReauth && !Model.IsQuotaCooling;
    public string SwitchButtonLabel => IsCurrentAccount ? "✓ 当前使用" : "切换账号";
    public string SwitchButtonTooltip => IsCurrentAccount
        ? "此账号已是本机当前激活的 Antigravity 账号（点击可重新同步凭据与指纹）"
        : Model.DisabledByUpstream ? "该账号已被 Google 上游封禁/停用，禁止切换"
        : Model.RequiresReauth ? "该账号需要在 AI-Tool 重新授权"
        : Model.IsQuotaCooling ? "该账号当前处于额度冷却期"
        : IsLeasedByOtherDevice ? "⚠ 高风险：该账号正被其他设备使用中！点击切换前将弹出风控确认"
        : "从 AI-Tool 安全拉取最新凭据 + 账号专属独立指纹，关闭运行中客户端后原子切换并重启";

    // 双配额盒：优先 Gemini 5H + Gemini 周配额；旧格式回退 Gemini 剩余 + Claude/3P
    private SyncQuotaWindowDto? FindWindow(params string[] ids)
    {
        if (Model.Windows is null) return null;
        foreach (string id in ids)
        {
            var w = Model.Windows.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
            if (w is not null) return w;
        }
        return null;
    }

    private SyncQuotaWindowDto? PrimaryWindow => FindWindow("gemini-5h", "gemini");
    private SyncQuotaWindowDto? SecondaryWindow => FindWindow("gemini-weekly", "claude-gpt-oss");
    private SyncQuotaWindowDto? ExtraClaudeWindow =>
        FindWindow("gemini-weekly") is not null ? FindWindow("claude-gpt-oss") : null;

    public string PrimaryLabel => string.Equals(PrimaryWindow?.Id, "gemini", StringComparison.OrdinalIgnoreCase)
        ? "Gemini 剩余"
        : "Gemini 5H";

    public string SecondaryLabel => string.Equals(SecondaryWindow?.Id, "claude-gpt-oss", StringComparison.OrdinalIgnoreCase)
        ? "Claude / 3P"
        : "Gemini 周配额";

    public int PrimaryRemainingPct => RemainingOf(PrimaryWindow);
    public int SecondaryRemainingPct => RemainingOf(SecondaryWindow);

    public int PrimaryBar => Math.Max(0, PrimaryRemainingPct);
    public int SecondaryBar => Math.Max(0, SecondaryRemainingPct);
    public string PrimaryDisplay => PrimaryRemainingPct < 0 ? "—" : $"{PrimaryRemainingPct}%";
    public string SecondaryDisplay => SecondaryRemainingPct < 0 ? "—" : $"{SecondaryRemainingPct}%";
    public string PrimaryBarColor => RemainingColor(PrimaryRemainingPct);
    public string SecondaryBarColor => RemainingColor(SecondaryRemainingPct);

    public string PrimaryResetDisplay => ResetDisplayOf(PrimaryWindow, PrimaryRemainingPct);
    public string SecondaryResetDisplay => ResetDisplayOf(SecondaryWindow, SecondaryRemainingPct);
    public string PrimaryTooltip => BuildQuotaTooltip(PrimaryLabel, PrimaryWindow, PrimaryRemainingPct);
    public string SecondaryTooltip => BuildQuotaTooltip(SecondaryLabel, SecondaryWindow, SecondaryRemainingPct);

    public string ClaudeExtraHint
    {
        get
        {
            var cw = ExtraClaudeWindow;
            int pct = RemainingOf(cw);
            return pct < 0 ? "" : $"Claude/3P 余 {pct}%";
        }
    }

    private static int RemainingOf(SyncQuotaWindowDto? w)
        => w?.UsedPercent is { } u ? (int)Math.Clamp(Math.Round(100 - u), 0, 100) : -1;

    private static string ResetDisplayOf(SyncQuotaWindowDto? w, int pct)
    {
        if (w is null) return "暂无配额数据";
        if (!string.IsNullOrWhiteSpace(w.ResetLabel) && w.ResetLabel.Trim() != "-")
            return w.ResetLabel.Trim();
        if (!string.IsNullOrWhiteSpace(w.ResetAtUtc) && DateTimeOffset.TryParse(w.ResetAtUtc, out var target))
        {
            var delta = target - DateTimeOffset.UtcNow;
            if (delta <= TimeSpan.Zero) return "即将重置";
            if (delta.TotalDays >= 1) return $"{(int)delta.TotalDays}天{delta.Hours}小时后重置";
            if (delta.TotalHours >= 1) return $"{(int)delta.TotalHours}小时{delta.Minutes}分后重置";
            return $"{Math.Max(1, (int)Math.Ceiling(delta.TotalMinutes))}分钟后重置";
        }
        return pct < 0 ? "暂无配额数据" : "重置时间未知";
    }

    private static string BuildQuotaTooltip(string label, SyncQuotaWindowDto? w, int remainingPct)
    {
        if (remainingPct < 0) return $"{label}：暂无观测数据";
        string usedText = w?.UsedPercent is { } u ? $"（已用 {u:0.#}%）" : "";
        string reset = ResetDisplayOf(w, remainingPct);
        return $"{label}：剩余 {remainingPct}%{usedText} · {reset}";
    }

    private static string RemainingColor(int pct) => pct < 0 ? "#64748B"
        : pct <= 15 ? "#DC2626"
        : pct < 50 ? "#D97706"
        : "#10B981";
}

/// <summary>账号管理页内嵌的「Antigravity (AI-Tool)」云端托管 Tab 控制器：由 AI-Tool 统一下发独立设备指纹 + 桌面独占防封号切号 + 日志回传。</summary>
public partial class GoogleAiToolAccountsViewModel : ObservableObject, IDisposable
{
    private readonly Action<CodexSyncWorkerStatus>? _workerStatusHandler;
    private int _disposed;
    private int _silentRefreshing;

    [ObservableProperty] private ObservableCollection<GoogleAiToolAccountRowVm> _accounts = new();
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private string _statusBannerText = "尚未连接 AI-Tool（请先在「系统设置」配置服务地址与同步令牌）";
    [ObservableProperty] private string _protectionBadgeText = "✓ 桌面独占防撞车已开启";
    [ObservableProperty] private bool _isExclusiveDesktopEnabled = true;
    [ObservableProperty] private string _usageSyncSummaryText = "";
    [ObservableProperty] private string _currentActiveLabel = "尚未通过 AI-Tool 切换 Antigravity 账号";

    public event Action<string>? Toast;
    public event Func<Task>? AccountSwitchedAsync;
    public event Action? AccountsChanged;
    internal Func<string, string, bool>? ConfirmRiskySwitch { get; set; }

    private bool ConfirmRisk(string title, string message)
        => ConfirmRiskySwitch?.Invoke(title, message)
           ?? MessageBox.Show(message, title, MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK;

    public GoogleAiToolAccountsViewModel()
    {
        if (AppServices.CodexSyncWorker is not null)
        {
            _workerStatusHandler = st =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is not null && !dispatcher.HasShutdownStarted)
                    _ = dispatcher.BeginInvoke(() => ApplyWorkerStatus(st));
                else
                    ApplyWorkerStatus(st);
            };
            AppServices.CodexSyncWorker.StatusChanged += _workerStatusHandler;
        }
        RefreshLocalStatus();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (_workerStatusHandler is not null && AppServices.CodexSyncWorker is not null)
            AppServices.CodexSyncWorker.StatusChanged -= _workerStatusHandler;
    }

    private void ApplyWorkerStatus(CodexSyncWorkerStatus st)
    {
        UsageSyncSummaryText = $"日志回传：待传 {st.GooglePendingUsageCount} 条 · 累计 {st.GoogleTotalUploadedCount} 条"
            + (st.LastGoogleUsageSyncAt is { } at ? $" · {at.ToLocalTime():HH:mm:ss}" : "");
    }

    private List<GoogleAiToolAccountRowVm> _filtered = new();
    public List<GoogleAiToolAccountRowVm> FilteredAccounts => _filtered;

    public int TotalCount => Accounts.Count;
    public int HealthyCount => Accounts.Count(a => a.StatusKind == "success");
    public bool IsEmpty => TotalCount == 0;
    public bool HasFilteredResults => _filtered.Count > 0;
    public bool ShowNoFilterMatch => !IsEmpty && !HasFilteredResults;

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    public void RefreshLocalStatus()
    {
        var sync = AppServices.Config?.AiToolSync;
        IsExclusiveDesktopEnabled = sync?.ExclusiveDesktopGoogleLease ?? true;
        ProtectionBadgeText = IsExclusiveDesktopEnabled
            ? "✓ 桌面独占防撞车：开启"
            : "⚠ 桌面独占：未开启（慎防双端并发）";

        if (!string.IsNullOrWhiteSpace(sync?.CurrentGoogleEmail))
        {
            var latest = AppServices.GoogleAiToolSwitcher?.GetLatestTimelineEntry();
            string fp = !string.IsNullOrWhiteSpace(latest?.DeviceProfileFingerprint)
                ? $" · 指纹 #{latest.DeviceProfileFingerprint}"
                : "";
            CurrentActiveLabel = $"当前激活：{sync.CurrentGoogleEmail}{fp}";
        }
        else
        {
            CurrentActiveLabel = "尚未通过 AI-Tool 切换 Antigravity 账号";
        }

        var st = AppServices.CodexSyncWorker?.GetStatus();
        if (st is not null)
            ApplyWorkerStatus(st);
    }

    [RelayCommand]
    public async Task LoadFromAiToolAsync()
    {
        if (IsLoading) return;
        RefreshLocalStatus();

        var sync = AppServices.Config?.AiToolSync;
        string? token = SyncTokenProtector.Unprotect(sync?.ProtectedSyncToken);
        if (sync is null || !sync.Enabled || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(sync.BaseUrl))
        {
            IsConnected = false;
            StatusBannerText = "未启用 AI-Tool 联动：请先前往「系统设置 → AI-Tool 安全联动」配置服务地址与同步令牌";
            Accounts = new ObservableCollection<GoogleAiToolAccountRowVm>();
            ApplyFilter();
            return;
        }

        IsLoading = true;
        StatusBannerText = "正在从 AI-Tool 安全拉取 Antigravity (Google) 账号列表…";
        try
        {
            var list = await AppServices.AiToolSyncClient.ListGoogleAccountsAsync(sync.BaseUrl, token, sync.ClientId);
            RebuildRows(list);
            IsConnected = true;
            // 状态横幅绝不暴露服务器域名
            StatusBannerText = $"已连接 AI-Tool · 共 {list.Count} 个 Antigravity 账号（更新于 {DateTime.Now:HH:mm:ss}）";
        }
        catch (Exception ex)
        {
            IsConnected = false;
            string detail = FormatSyncError(ex);
            StatusBannerText = $"拉取失败：{detail}";
            Toast?.Invoke($"从 AI-Tool 拉取 Antigravity 账号失败：{detail}");
        }
        finally
        {
            IsLoading = false;
            RefreshLocalStatus();
        }
    }

    [RelayCommand]
    public async Task SwitchGoogleAccountAsync(GoogleAiToolAccountRowVm? row)
    {
        if (row is null || IsLoading) return;
        var sync = AppServices.Config?.AiToolSync;
        string? token = SyncTokenProtector.Unprotect(sync?.ProtectedSyncToken);
        if (sync is null || !sync.Enabled || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(sync.BaseUrl))
        {
            Toast?.Invoke("请先在「系统设置」启用并配置 AI-Tool 服务地址与同步令牌");
            return;
        }

        string deviceId = sync.EnsureDeviceId();
        string deviceName = sync.EffectiveDeviceName;
        bool forceTakeover = false;

        // 1. 切换前风控拦截：检测是否被其他电脑占用，或在关闭「桌面独占」的情况下仍处于代理池启用态
        if (row.IsLeasedByOtherDevice)
        {
            string holderDetails = AiToolSyncClient.FormatLeaseHolderDetails(row.Model.ActiveLease);
            bool ok = ConfirmRisk(
                "⚠ 同账号多机并发风险警告",
                $"账号「{row.DisplayName}」（{row.Email}）当前正被其他设备占用：\n\n{holderDetails}\n\n同一 Google / Antigravity 账号在多台设备并发使用（双 IP / 相同指纹冲突）极易触发风控甚至封号。\n\n请确认对方设备已完全关闭 Antigravity 或已切换至其他账号。是否仍要强制接管并切换？");
            if (!ok)
            {
                Toast?.Invoke("已取消切换，避免多机并发风控");
                return;
            }
            forceTakeover = true;
        }
        else if (row.IsProxyActiveInAiTool && !sync.ExclusiveDesktopGoogleLease)
        {
            bool ok = ConfirmRisk(
                "⚠ 代理池并发风险警告",
                $"账号「{row.DisplayName}」（{row.Email}）当前仍在 AI-Tool 代理池启用中，且本机未开启「桌面独占」。\n\n同时在代理池与桌面端使用同一账号存在双 IP 并发封号风险。\n\n建议先前往「系统设置」开启桌面独占。是否仍要继续切换？");
            if (!ok)
            {
                Toast?.Invoke("已取消切换（建议先开启「桌面独占」防撞车）");
                return;
            }
        }

        IsLoading = true;
        StatusBannerText = $"正在安全申请 {row.DisplayName} 的最新凭据与独立设备指纹…";
        try
        {
            // 2. 切换前先在后台线程采集旧账号可能残留的本机 Antigravity 用量日志（避免 SQLite 全库扫描卡死 UI）
            await Task.Run(() =>
            {
                try { AppServices.GoogleUsageCollector?.CollectNewEvents(forceRefresh: true); } catch { }
            });

            // 3. 向 AI-Tool 申请租约（携带本机稳定 DeviceId/DeviceName；遇 409 lease_conflict 弹窗二次确认）
            SyncGoogleLeaseDto lease;
            try
            {
                lease = await AppServices.AiToolSyncClient.LeaseGoogleCredentialAsync(
                    sync.BaseUrl, token, sync.ClientId, row.Id,
                    forceRefresh: false,
                    exclusiveDesktop: sync.ExclusiveDesktopGoogleLease,
                    deviceId: deviceId,
                    deviceName: deviceName,
                    forceTakeover: forceTakeover,
                    leasePurpose: "desktop");
            }
            catch (AiToolSyncException conflictEx) when (string.Equals(conflictEx.ErrorCode, "lease_conflict", StringComparison.OrdinalIgnoreCase))
            {
                string holderInfo = conflictEx.ConflictHolder is not null
                    ? AiToolSyncClient.FormatLeaseHolderDetails(conflictEx.ConflictHolder)
                    : conflictEx.Message;
                bool takeover = ConfirmRisk(
                    "⚠ 同账号多机并发风险警告",
                    $"AI-Tool 服务端检测到账号「{row.DisplayName}」（{row.Email}）正在被其他设备占用：\n\n{holderInfo}\n\n强行接管可能导致多机并发触发封号风控。请确认对方设备已退出客户端或已切走。\n\n是否强制接管该账号？");
                if (!takeover)
                {
                    Toast?.Invoke("已取消接管，避免多机同时使用同一账号");
                    try
                    {
                        var latest = await AppServices.AiToolSyncClient.ListGoogleAccountsAsync(sync.BaseUrl, token, sync.ClientId);
                        RebuildRows(latest);
                    }
                    catch { }
                    return;
                }
                lease = await AppServices.AiToolSyncClient.LeaseGoogleCredentialAsync(
                    sync.BaseUrl, token, sync.ClientId, row.Id,
                    forceRefresh: false,
                    exclusiveDesktop: sync.ExclusiveDesktopGoogleLease,
                    deviceId: deviceId,
                    deviceName: deviceName,
                    forceTakeover: true,
                    leasePurpose: "desktop");
            }

            // 4. 关闭运行中客户端 → 写入 AI-Tool 下发的专属 4 元组设备指纹 → 写入凭据 → 重启原运行程序
            var result = await AppServices.GoogleAiToolSwitcher.ApplyLeaseAsync(
                lease, AppServices.AccountStore, AppServices.SwitchService, AppServices.Config!,
                liveWindows: row.Model.Windows,
                lastQuotaCheckedAt: row.Model.LastQuotaCheckedAt);

            if (!result.Success)
            {
                StatusBannerText = result.Message;
                Toast?.Invoke(result.Message);
                return;
            }

            AppServices.RecordSwitchedAccountForEnhancement(lease.Email);
            AppServices.SaveConfigInBackground();

            // 同步刷新内存中的卡片状态（指纹摘要 + 桌面独占态 + 当前本机租约标记 + 当前使用高亮）
            foreach (var other in Accounts)
            {
                if (!string.Equals(other.Id, row.Id, StringComparison.OrdinalIgnoreCase)
                    && AiToolSyncClient.IsLeaseHeldByCurrentDevice(other.Model.ActiveLease, deviceId, sync.ClientId))
                {
                    other.Model.ActiveLease = null;
                }
            }
            row.Model.IsEnabled = lease.ProxyEnabled;
            row.Model.ActiveLease = lease.ActiveLease ?? new SyncActiveLeaseDto
            {
                ClientId = sync.ClientId,
                DeviceId = deviceId,
                DeviceName = deviceName,
                LeasedAt = DateTimeOffset.UtcNow.ToString("O"),
            };
            if (!string.IsNullOrEmpty(result.FingerprintShort))
            {
                row.Model.HasDeviceProfile = true;
                row.Model.DeviceProfileFingerprint = result.FingerprintShort;
            }
            var models = Accounts.Select(a => a.Model).ToList();
            RebuildRows(models);
            RefreshLocalStatus();

            IsConnected = true;
            StatusBannerText = result.Message;
            Toast?.Invoke(result.Message);

            if (AccountSwitchedAsync is not null)
                await AccountSwitchedAsync.Invoke();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[google-sync] 切换 Antigravity 账号失败：{ex.Message}");
            string detail = FormatSyncError(ex);
            StatusBannerText = $"切号失败：{detail}";
            Toast?.Invoke($"切换 Antigravity 账号失败：{detail}");
        }
        finally
        {
            IsLoading = false;
            RefreshLocalStatus();
        }
    }

    [RelayCommand]
    public async Task RefreshRemoteQuotaAsync(GoogleAiToolAccountRowVm? row)
    {
        if (row is null || IsLoading) return;
        var sync = AppServices.Config?.AiToolSync;
        string? token = SyncTokenProtector.Unprotect(sync?.ProtectedSyncToken);
        if (sync is null || !sync.Enabled || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(sync.BaseUrl)) return;

        IsLoading = true;
        try
        {
            await AppServices.AiToolSyncClient.RefreshGoogleQuotaAsync(sync.BaseUrl, token, sync.ClientId, row.Id);
            var list = await AppServices.AiToolSyncClient.ListGoogleAccountsAsync(sync.BaseUrl, token, sync.ClientId);
            RebuildRows(list);
            IsConnected = true;
            Toast?.Invoke($"已刷新 {row.DisplayName} 最新额度");
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"刷新额度失败：{FormatSyncError(ex)}");
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    /// 后台定时通过 AI-Tool 服务端安全刷新所有健康 Antigravity 账号额度（完全经 AI-Tool 服务端代理池查询，绝不从本机 IP 直连 Google）。
    /// </summary>
    public async Task<(int Refreshed, int Failed)> RefreshAllQuotasSilentlyAsync(bool forceAll = false, CancellationToken ct = default)
    {
        if (Interlocked.Exchange(ref _silentRefreshing, 1) != 0)
            return (0, 0);
        try
        {
            var sync = AppServices.Config?.AiToolSync;
            string? token = SyncTokenProtector.Unprotect(sync?.ProtectedSyncToken);
            if (sync is null || !sync.Enabled || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(sync.BaseUrl))
                return (0, 0);

            var initialList = await AppServices.AiToolSyncClient.ListGoogleAccountsAsync(sync.BaseUrl, token, sync.ClientId, ct);
            if (ct.IsCancellationRequested) return (0, 0);

            // 先把最新列表呈现到界面
            RebuildRows(initialList);
            IsConnected = true;

            var nowUtc = DateTimeOffset.UtcNow;
            var targets = initialList.Where(a =>
            {
                if (a.DisabledByUpstream || a.RequiresReauth) return false;
                if (!forceAll && !string.IsNullOrWhiteSpace(a.LastQuotaCheckedAt)
                    && DateTimeOffset.TryParse(a.LastQuotaCheckedAt, out var checkedAt)
                    && (nowUtc - checkedAt.ToUniversalTime()) < TimeSpan.FromSeconds(50))
                {
                    return false;
                }
                return true;
            }).ToList();

            int ok = 0, fail = 0;
            if (targets.Count > 0)
            {
                using var sem = new SemaphoreSlim(2);
                var tasks = targets.Select(async (acct, idx) =>
                {
                    if (idx > 0)
                        await Task.Delay(Math.Min(idx * 200, 1000), ct);
                    await sem.WaitAsync(ct);
                    try
                    {
                        await AppServices.AiToolSyncClient.RefreshGoogleQuotaAsync(sync.BaseUrl, token, sync.ClientId, acct.Id, ct);
                        Interlocked.Increment(ref ok);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref fail);
                        AppLog.Debug($"[google-sync] 自动刷新 {acct.DisplayName} 额度失败：{ex.Message}");
                    }
                    finally
                    {
                        sem.Release();
                    }
                }).ToList();

                await Task.WhenAll(tasks);

                if (ok > 0 && !ct.IsCancellationRequested)
                {
                    var latest = await AppServices.AiToolSyncClient.ListGoogleAccountsAsync(sync.BaseUrl, token, sync.ClientId, ct);
                    RebuildRows(latest);
                    StatusBannerText = $"已连接 AI-Tool · 共 {latest.Count} 个 Antigravity 账号（自动刷额于 {DateTime.Now:HH:mm:ss}）";
                }
                else
                {
                    StatusBannerText = $"已连接 AI-Tool · 共 {initialList.Count} 个 Antigravity 账号（更新于 {DateTime.Now:HH:mm:ss}）";
                }
            }
            else
            {
                StatusBannerText = $"已连接 AI-Tool · 共 {initialList.Count} 个 Antigravity 账号（更新于 {DateTime.Now:HH:mm:ss}）";
            }

            RefreshLocalStatus();
            return (ok, fail);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (0, 0);
        }
        catch (Exception ex)
        {
            AppLog.Debug($"[google-sync] 后台自动刷新 Antigravity 额度异常：{ex.Message}");
            return (0, 1);
        }
        finally
        {
            Interlocked.Exchange(ref _silentRefreshing, 0);
        }
    }

    [RelayCommand]
    public async Task SyncUsageNowAsync()
    {
        if (AppServices.CodexSyncWorker is null || IsLoading) return;
        IsLoading = true;
        try
        {
            var (uploaded, pending, err) = await AppServices.CodexSyncWorker.RunSyncOnceAsync(forceRefreshSources: true);
            RefreshLocalStatus();
            Toast?.Invoke(string.IsNullOrWhiteSpace(err)
                ? $"已同步本地调用日志：本次入库 {uploaded} 条，待传 {pending} 条"
                : $"日志同步异常：{err}（待传 {pending} 条）");
        }
        finally
        {
            IsLoading = false;
        }
    }

    private static string FormatSyncError(Exception ex)
        => ex is AiToolSyncException syncEx && string.Equals(syncEx.ErrorCode, "insufficient_scope", StringComparison.OrdinalIgnoreCase)
            ? $"{syncEx.Message}（请在 AI-Tool「系统设置 → 安全」点击该客户端的「补齐权限」）"
            : ex.Message;

    private void RebuildRows(List<SyncGoogleAccountDto> list)
    {
        var sync = AppServices.Config?.AiToolSync;
        string? activeId = sync?.CurrentGoogleAiToolAccountId;
        var rows = list.Select(item =>
            new GoogleAiToolAccountRowVm(
                item,
                !string.IsNullOrWhiteSpace(activeId) && string.Equals(item.Id, activeId, StringComparison.OrdinalIgnoreCase),
                sync?.DeviceId,
                sync?.ClientId))
            .ToList();
        Accounts = new ObservableCollection<GoogleAiToolAccountRowVm>(rows);
        ApplyFilter();
        AccountsChanged?.Invoke();
    }

    private void ApplyFilter()
    {
        string q = SearchText?.Trim() ?? "";
        _filtered = Accounts.Where(a =>
            string.IsNullOrEmpty(q)
            || a.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || a.Email.Contains(q, StringComparison.OrdinalIgnoreCase)
            || a.DeviceProfileFingerprintMatch(q))
            .ToList();

        OnPropertyChanged(nameof(FilteredAccounts));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(HealthyCount));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasFilteredResults));
        OnPropertyChanged(nameof(ShowNoFilterMatch));
    }
}

file static class GoogleRowSearchExtensions
{
    public static bool DeviceProfileFingerprintMatch(this GoogleAiToolAccountRowVm row, string q)
        => !string.IsNullOrEmpty(row.Model.DeviceProfileFingerprint)
           && row.Model.DeviceProfileFingerprint.Contains(q, StringComparison.OrdinalIgnoreCase);
}
