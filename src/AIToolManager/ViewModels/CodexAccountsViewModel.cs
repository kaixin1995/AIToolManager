using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.AiToolSync;
using Core.Common.Config;
using Core.Common.Logging;

namespace AIToolManager.App.ViewModels;

/// <summary>单张 AI-Tool Codex 远端账号卡片视图模型。</summary>
public sealed class CodexAccountRowVm : ObservableObject
{
    public SyncCodexAccountDto Model { get; }
    public bool IsCurrentAccount { get; }
    public bool IsLeasedByOtherDevice { get; }
    public string OtherDeviceLeaseBadgeText => $"他机使用中 · {AiToolSyncClient.FormatLeaseHolderShort(Model.ActiveLease)}";
    public string OtherDeviceLeaseTooltip => $"⚠ 高风险：该 Codex 账号正被其他设备占用中\n{AiToolSyncClient.FormatLeaseHolderDetails(Model.ActiveLease)}\n多台设备并发使用同一账号可能触发令牌踩踏或风控";

    public CodexAccountRowVm(
        SyncCodexAccountDto model,
        bool isCurrent,
        string? localDeviceId = null,
        string? localClientId = null)
    {
        Model = model;
        IsCurrentAccount = isCurrent;
        IsLeasedByOtherDevice = AiToolSyncClient.IsLeaseHeldByOtherDevice(model.ActiveLease, localDeviceId, localClientId);
    }

    public string Id => Model.Id;
    public string DisplayName => string.IsNullOrWhiteSpace(Model.DisplayName) ? (Model.Email ?? Model.Id) : Model.DisplayName;
    public string Email => Model.Email ?? "";
    public string WorkspaceShort => string.IsNullOrWhiteSpace(Model.AccountId)
        ? ""
        : (Model.AccountId.Length > 12 ? $"WS {Model.AccountId[..12]}…" : $"WS {Model.AccountId}");
    public string PlanBadge => string.IsNullOrWhiteSpace(Model.PlanType) ? "CODEX" : Model.PlanType.Trim().ToUpperInvariant();

    // 浅色/深色主题均具备良好对比度的套餐徽章色值
    public string PlanColor => PlanBadge switch
    {
        "PRO" => "#7C3AED",
        "TEAM" or "BUSINESS" => "#0284C7",
        "PLUS" => "#059669",
        _ => "#64748B",
    };

    public string PlanBgColor => PlanBadge switch
    {
        "PRO" => "#1A7C3AED",
        "TEAM" or "BUSINESS" => "#1A0284C7",
        "PLUS" => "#1A059669",
        _ => "#1A64748B",
    };

    public string Status => Model.RequiresReauth ? "需重授权"
        : Model.IsQuotaCooling ? "额度冷却"
        : !Model.IsEnabled ? "代理已停"
        : "正常";

    public string StatusKind => Model.RequiresReauth ? "error"
        : Model.IsQuotaCooling ? "warning"
        : !Model.IsEnabled ? "muted"
        : "success";

    // 与服务端策略一致：仅拦截需重授权与额度冷却；代理侧手动停用的账号允许切号供本机 Codex 桌面端独占使用
    public bool CanSwitch => !Model.RequiresReauth && !Model.IsQuotaCooling;
    public string SwitchButtonLabel => IsCurrentAccount ? "✓ 当前使用" : "切换账号";
    public string SwitchButtonTooltip => IsCurrentAccount
        ? "此账号已是本机当前激活的 Codex 账号（点击可重新从 AI-Tool 同步最新凭据）"
        : Model.RequiresReauth ? "该账号需要重新授权后方可切换"
        : Model.IsQuotaCooling ? "该账号当前处于额度冷却期，暂不可切换"
        : !Model.IsEnabled ? "该账号在 AI-Tool 代理池已停用，仍可安全切号供本机 Codex 桌面端独占使用"
        : "从 AI-Tool 安全申请最新 OAuth 凭据并写入 ~/.codex/auth.json";

    // 将 AI-Tool 的「已用百分比」换算为与 Antigravity 一致的「剩余百分比」展示，直观一眼看余量
    public int FiveHourRemainingPct => Model.FiveHourUsedPercent is { } u ? (int)Math.Clamp(Math.Round(100 - u), 0, 100) : -1;
    public int WeeklyRemainingPct => Model.WeeklyUsedPercent is { } u ? (int)Math.Clamp(Math.Round(100 - u), 0, 100) : -1;

    public int FiveHourBar => Math.Max(0, FiveHourRemainingPct);
    public int WeeklyBar => Math.Max(0, WeeklyRemainingPct);
    public string FiveHourDisplay => FiveHourRemainingPct < 0 ? "—" : $"{FiveHourRemainingPct}%";
    public string WeeklyDisplay => WeeklyRemainingPct < 0 ? "—" : $"{WeeklyRemainingPct}%";
    public string FiveHourBarColor => RemainingColor(FiveHourRemainingPct);
    public string WeeklyBarColor => RemainingColor(WeeklyRemainingPct);

    public string FiveHourCountdown => FindWindowReset("five-hour");
    public string WeeklyCountdown => FindWindowReset("weekly");

    public string FiveHourResetDisplay => string.IsNullOrEmpty(FiveHourCountdown)
        ? (FiveHourRemainingPct < 0 ? "暂无配额数据" : "重置时间未知")
        : FiveHourCountdown;

    public string WeeklyResetDisplay => string.IsNullOrEmpty(WeeklyCountdown)
        ? (WeeklyRemainingPct < 0 ? "暂无配额数据" : "重置时间未知")
        : WeeklyCountdown;

    public string FiveHourTooltip => BuildQuotaTooltip("5H 窗口", FiveHourRemainingPct, Model.FiveHourUsedPercent, FiveHourCountdown);
    public string WeeklyTooltip => BuildQuotaTooltip("周配额", WeeklyRemainingPct, Model.WeeklyUsedPercent, WeeklyCountdown);

    public string TokenExpiresHint
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Model.TokenExpiresAt)) return "";
            if (!DateTimeOffset.TryParse(Model.TokenExpiresAt, out var exp)) return "";
            var left = exp - DateTimeOffset.UtcNow;
            if (left <= TimeSpan.Zero) return "Token 已过期（切号时由服务端自动刷新）";
            if (left.TotalDays >= 1) return $"Token 剩余 {(int)left.TotalDays} 天";
            return $"Token 剩余 {Math.Max(1, (int)left.TotalHours)} 小时";
        }
    }

    private string FindWindowReset(string id)
    {
        var w = Model.Windows?.FirstOrDefault(x => string.Equals(x.Id, id, StringComparison.OrdinalIgnoreCase));
        if (w is null) return "";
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
        return "";
    }

    private static string BuildQuotaTooltip(string label, int remainingPct, double? usedPct, string countdown)
    {
        if (remainingPct < 0) return $"{label}：暂无观测数据";
        string usedText = usedPct is { } u ? $"（已用 {u:0.#}%）" : "";
        return string.IsNullOrEmpty(countdown)
            ? $"{label}：剩余 {remainingPct}%{usedText}"
            : $"{label}：剩余 {remainingPct}%{usedText} · {countdown}";
    }

    private static string RemainingColor(int pct) => pct < 0 ? "#64748B"
        : pct <= 15 ? "#DC2626"
        : pct < 50 ? "#D97706"
        : "#10B981";
}

/// <summary>账号管理页内嵌的「Codex (AI-Tool)」Tab 控制器：安全拉取账号、官方切号、配置自检与日志回传。</summary>
public partial class CodexAccountsViewModel : ObservableObject, IDisposable
{
    private readonly Action<CodexSyncWorkerStatus>? _workerStatusHandler;
    private int _disposed;
    private int _silentRefreshing;
    private int _localStatusSeq;

    [ObservableProperty] private ObservableCollection<CodexAccountRowVm> _accounts = new();
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private string _statusBannerText = "尚未连接 AI-Tool（请先在「系统设置」配置服务地址与同步令牌）";
    [ObservableProperty] private string _officialConfigStatusText = "纯官方配置";
    [ObservableProperty] private bool _isOfficialConfigClean = true;
    [ObservableProperty] private string _usageSyncSummaryText = "";
    [ObservableProperty] private string _currentActiveLabel = "当前未登录 Codex 账号";

    public event Action<string>? Toast;
    internal Func<string, string, bool>? ConfirmRiskySwitch { get; set; }

    private bool ConfirmRisk(string title, string message)
        => ConfirmRiskySwitch?.Invoke(title, message)
           ?? MessageBox.Show(message, title, MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK;

    public CodexAccountsViewModel()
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
        UsageSyncSummaryText = $"日志回传：待传 {st.PendingUsageCount} 条 · 累计 {st.TotalUploadedCount} 条"
            + (st.LastUsageSyncAt is { } at ? $" · {at.ToLocalTime():HH:mm:ss}" : "");
    }

    private List<CodexAccountRowVm> _filtered = new();
    public List<CodexAccountRowVm> FilteredAccounts => _filtered;

    public int TotalCount => Accounts.Count;
    public int HealthyCount => Accounts.Count(a => a.StatusKind == "success");
    public bool IsEmpty => TotalCount == 0;
    public bool HasFilteredResults => _filtered.Count > 0;
    public bool ShowNoFilterMatch => !IsEmpty && !HasFilteredResults;

    partial void OnSearchTextChanged(string value) => ApplyFilter();

    public void RefreshLocalStatus()
    {
        RefreshLocalSyncFields();
        // 读取 ~/.codex/config.toml 与 auth.json 放到后台线程池，绝不阻塞 UI 线程
        _ = RefreshLocalFilesAsync();
    }

    public async Task RefreshLocalStatusAsync()
    {
        RefreshLocalSyncFields();
        await RefreshLocalFilesAsync();
    }

    private void RefreshLocalSyncFields()
    {
        var sync = AppServices.Config?.AiToolSync;
        if (!string.IsNullOrWhiteSpace(sync?.CurrentCodexEmail))
        {
            CurrentActiveLabel = $"当前激活：{sync.CurrentCodexEmail}"
                + (string.IsNullOrWhiteSpace(sync.CurrentCodexWorkspaceId) ? "" : $" ({sync.CurrentCodexWorkspaceId[..Math.Min(8, sync.CurrentCodexWorkspaceId.Length)]})");
        }

        var st = AppServices.CodexSyncWorker?.GetStatus();
        if (st is not null)
            ApplyWorkerStatus(st);
    }

    private async Task RefreshLocalFilesAsync()
    {
        var switcher = AppServices.CodexSwitcher;
        if (switcher is null || Volatile.Read(ref _disposed) != 0) return;

        int seq = Interlocked.Increment(ref _localStatusSeq);
        var (cfgStatus, currentAuth) = await Task.Run(() =>
        {
            var cfg = switcher.InspectConfigStatus();
            var auth = switcher.ReadCurrentAuth();
            return (cfg, auth);
        });
        if (Volatile.Read(ref _disposed) != 0 || seq != Volatile.Read(ref _localStatusSeq))
            return;

        void Apply()
        {
            if (Volatile.Read(ref _disposed) != 0 || seq != Volatile.Read(ref _localStatusSeq)) return;
            IsOfficialConfigClean = cfgStatus.IsPureOfficial;
            OfficialConfigStatusText = cfgStatus.IsPureOfficial
                ? "✓ 本地配置：纯官方"
                : $"⚠ 非官方配置（{cfgStatus.DetectedModelProvider ?? "custom"}）";

            var sync = AppServices.Config?.AiToolSync;
            if (!string.IsNullOrWhiteSpace(sync?.CurrentCodexEmail))
            {
                CurrentActiveLabel = $"当前激活：{sync.CurrentCodexEmail}"
                    + (string.IsNullOrWhiteSpace(sync.CurrentCodexWorkspaceId) ? "" : $" ({sync.CurrentCodexWorkspaceId[..Math.Min(8, sync.CurrentCodexWorkspaceId.Length)]})");
            }
            else if (currentAuth?.Tokens is not null && !string.IsNullOrWhiteSpace(currentAuth.Tokens.AccessToken))
            {
                CurrentActiveLabel = $"本机已有 auth.json 登录态（WS {currentAuth.Tokens.AccountId ?? "unknown"}）";
            }
            else
            {
                CurrentActiveLabel = "本机尚未登录 Codex 账号";
            }
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess()) Apply();
        else if (!dispatcher.HasShutdownStarted) await dispatcher.InvokeAsync(Apply);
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
            Accounts = new ObservableCollection<CodexAccountRowVm>();
            ApplyFilter();
            return;
        }

        IsLoading = true;
        StatusBannerText = "正在从 AI-Tool 安全拉取 Codex 账号列表…";
        try
        {
            var list = await AppServices.AiToolSyncClient.ListCodexAccountsAsync(sync.BaseUrl, token, sync.ClientId);
            RebuildRows(list);
            IsConnected = true;
            // 状态横幅不展示用户服务器完整域名，避免日常使用或截图时泄露隐私地址
            StatusBannerText = $"已连接 AI-Tool · 共 {list.Count} 个 Codex 账号（更新于 {DateTime.Now:HH:mm:ss}）";
        }
        catch (Exception ex)
        {
            IsConnected = false;
            string detail = FormatSyncError(ex);
            StatusBannerText = $"拉取失败：{detail}";
            Toast?.Invoke($"从 AI-Tool 拉取 Codex 账号失败：{detail}");
        }
        finally
        {
            IsLoading = false;
            await RefreshLocalStatusAsync();
        }
    }

    [RelayCommand]
    public async Task SwitchCodexAccountAsync(CodexAccountRowVm? row)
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

        if (row.IsLeasedByOtherDevice)
        {
            string holderDetails = AiToolSyncClient.FormatLeaseHolderDetails(row.Model.ActiveLease);
            bool ok = ConfirmRisk(
                "⚠ 同账号多机并发风险警告",
                $"Codex 账号「{row.DisplayName}」（{row.Email}）当前正被其他设备占用：\n\n{holderDetails}\n\n多台电脑并发使用同一账号容易导致 refresh_token 互踩或风控限制。\n\n请确认对方设备已关闭 Codex 或已切走。是否仍要强制接管？");
            if (!ok)
            {
                Toast?.Invoke("已取消切换，避免多机并发风控");
                return;
            }
            forceTakeover = true;
        }

        IsLoading = true;
        StatusBannerText = $"正在向 AI-Tool 申请 {row.DisplayName} 的最新凭据租约…";
        try
        {
            // 先在后台线程采集切换前残留的本地用量日志（扫描 rollout / SQLite），绝不阻塞 UI 线程
            await Task.Run(() =>
            {
                try { AppServices.CodexUsageCollector?.CollectNewEvents(); } catch { }
            });

            SyncCodexLeaseDto lease;
            try
            {
                lease = await AppServices.AiToolSyncClient.LeaseCodexCredentialAsync(
                    sync.BaseUrl, token, sync.ClientId, row.Id,
                    forceRefresh: false,
                    deviceId: deviceId,
                    deviceName: deviceName,
                    forceTakeover: forceTakeover);
            }
            catch (AiToolSyncException conflictEx) when (string.Equals(conflictEx.ErrorCode, "lease_conflict", StringComparison.OrdinalIgnoreCase))
            {
                string holderInfo = conflictEx.ConflictHolder is not null
                    ? AiToolSyncClient.FormatLeaseHolderDetails(conflictEx.ConflictHolder)
                    : conflictEx.Message;
                bool takeover = ConfirmRisk(
                    "⚠ 同账号多机并发风险警告",
                    $"AI-Tool 服务端检测到 Codex 账号「{row.DisplayName}」（{row.Email}）正在被其他设备占用：\n\n{holderInfo}\n\n请确认对方设备已退出客户端或已切走。是否强制接管该账号？");
                if (!takeover)
                {
                    Toast?.Invoke("已取消接管，避免多机同时使用同一账号");
                    try
                    {
                        var latest = await AppServices.AiToolSyncClient.ListCodexAccountsAsync(sync.BaseUrl, token, sync.ClientId);
                        RebuildRows(latest);
                    }
                    catch { }
                    return;
                }
                lease = await AppServices.AiToolSyncClient.LeaseCodexCredentialAsync(
                    sync.BaseUrl, token, sync.ClientId, row.Id,
                    forceRefresh: false,
                    deviceId: deviceId,
                    deviceName: deviceName,
                    forceTakeover: true);
            }

            var result = await AppServices.CodexSwitcher.ApplyLeaseAsync(
                lease,
                AppServices.Config!,
                ensureOfficialConfig: true,
                restartRunningDesktopIfNeeded: sync.AutoRestartCodexDesktopOnSwitch);

            if (!result.Success)
            {
                Toast?.Invoke(result.Message);
                StatusBannerText = result.Message;
                return;
            }

            // 若尚未开启 Codex 进程代理目标，给出温和提示（不强改用户代理开关）
            bool codexProxyOn = AppServices.Config?.Proxy?.Targets?.ProxyCodexDesktop == true
                || AppServices.Config?.Proxy?.Targets?.ProxyCodexCli == true;
            AppServices.SaveConfigInBackground();

            foreach (var other in Accounts)
            {
                if (!string.Equals(other.Id, row.Id, StringComparison.OrdinalIgnoreCase)
                    && AiToolSyncClient.IsLeaseHeldByCurrentDevice(other.Model.ActiveLease, deviceId, sync.ClientId))
                {
                    other.Model.ActiveLease = null;
                }
            }
            row.Model.ActiveLease = lease.ActiveLease ?? new SyncActiveLeaseDto
            {
                ClientId = sync.ClientId,
                DeviceId = deviceId,
                DeviceName = deviceName,
                LeasedAt = DateTimeOffset.UtcNow.ToString("O"),
            };

            // 重新标记当前激活卡片
            var models = Accounts.Select(a => a.Model).ToList();
            RebuildRows(models);

            string msg = result.Message;
            if (!codexProxyOn)
                msg += "（提示：可在「进程代理」页勾选 Codex Desktop / CLI 分流）";
            IsConnected = true;
            StatusBannerText = msg;
            Toast?.Invoke(msg);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[codex-sync] 切换 Codex 账号失败：{ex.Message}");
            string detail = FormatSyncError(ex);
            StatusBannerText = $"切号失败：{detail}";
            Toast?.Invoke($"切换 Codex 账号失败：{detail}");
        }
        finally
        {
            IsLoading = false;
            await RefreshLocalStatusAsync();
        }
    }

    [RelayCommand]
    public async Task RefreshRemoteQuotaAsync(CodexAccountRowVm? row)
    {
        if (row is null || IsLoading) return;
        var sync = AppServices.Config?.AiToolSync;
        string? token = SyncTokenProtector.Unprotect(sync?.ProtectedSyncToken);
        if (sync is null || !sync.Enabled || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(sync.BaseUrl)) return;

        IsLoading = true;
        try
        {
            await AppServices.AiToolSyncClient.RefreshCodexQuotaAsync(sync.BaseUrl, token, sync.ClientId, row.Id);
            var list = await AppServices.AiToolSyncClient.ListCodexAccountsAsync(sync.BaseUrl, token, sync.ClientId);
            RebuildRows(list);
            IsConnected = true;
            Toast?.Invoke($"已刷新 {row.DisplayName} 额度");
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
    /// 后台定时通过 AI-Tool 服务端安全刷新所有健康 Codex 账号额度（完全经 AI-Tool 服务端刷新，绝不从本机 IP 额外探测上游）。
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

            var initialList = await AppServices.AiToolSyncClient.ListCodexAccountsAsync(sync.BaseUrl, token, sync.ClientId, ct);
            if (ct.IsCancellationRequested) return (0, 0);

            RebuildRows(initialList);
            IsConnected = true;

            var nowUtc = DateTimeOffset.UtcNow;
            var targets = initialList.Where(a =>
            {
                if (a.RequiresReauth) return false;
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
                        await AppServices.AiToolSyncClient.RefreshCodexQuotaAsync(sync.BaseUrl, token, sync.ClientId, acct.Id, ct);
                        Interlocked.Increment(ref ok);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref fail);
                        AppLog.Debug($"[codex-sync] 自动刷新 {acct.DisplayName} 额度失败：{ex.Message}");
                    }
                    finally
                    {
                        sem.Release();
                    }
                }).ToList();

                await Task.WhenAll(tasks);

                if (ok > 0 && !ct.IsCancellationRequested)
                {
                    var latest = await AppServices.AiToolSyncClient.ListCodexAccountsAsync(sync.BaseUrl, token, sync.ClientId, ct);
                    RebuildRows(latest);
                    StatusBannerText = $"已连接 AI-Tool · 共 {latest.Count} 个 Codex 账号（自动刷额于 {DateTime.Now:HH:mm:ss}）";
                }
                else
                {
                    StatusBannerText = $"已连接 AI-Tool · 共 {initialList.Count} 个 Codex 账号（更新于 {DateTime.Now:HH:mm:ss}）";
                }
            }
            else
            {
                StatusBannerText = $"已连接 AI-Tool · 共 {initialList.Count} 个 Codex 账号（更新于 {DateTime.Now:HH:mm:ss}）";
            }

            await RefreshLocalStatusAsync();
            return (ok, fail);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return (0, 0);
        }
        catch (Exception ex)
        {
            AppLog.Debug($"[codex-sync] 后台自动刷新 Codex 额度异常：{ex.Message}");
            return (0, 1);
        }
        finally
        {
            Interlocked.Exchange(ref _silentRefreshing, 0);
        }
    }

    [RelayCommand]
    public async Task RestoreOfficialConfigAsync()
    {
        bool cleaned = await Task.Run(() => AppServices.CodexSwitcher.EnsurePureOfficialConfig(out _));
        await RefreshLocalStatusAsync();
        Toast?.Invoke(cleaned
            ? "已恢复 ~/.codex/config.toml 为纯官方配置（原文件已备份）"
            : "~/.codex/config.toml 当前已是纯官方配置");
    }

    [RelayCommand]
    public async Task SyncUsageNowAsync()
    {
        if (AppServices.CodexSyncWorker is null || IsLoading) return;
        IsLoading = true;
        try
        {
            var (uploaded, pending, err) = await AppServices.CodexSyncWorker.RunSyncOnceAsync(forceRefreshSources: true);
            await RefreshLocalStatusAsync();
            Toast?.Invoke(string.IsNullOrWhiteSpace(err)
                ? $"已同步本地 Codex 调用日志：本次入库 {uploaded} 条，待传 {pending} 条"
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

    private void RebuildRows(List<SyncCodexAccountDto> list)
    {
        var sync = AppServices.Config?.AiToolSync;
        string? activeId = sync?.CurrentCodexAccountId;
        var rows = list.Select(item =>
            new CodexAccountRowVm(
                item,
                !string.IsNullOrWhiteSpace(activeId) && string.Equals(item.Id, activeId, StringComparison.OrdinalIgnoreCase),
                sync?.DeviceId,
                sync?.ClientId))
            .ToList();
        Accounts = new ObservableCollection<CodexAccountRowVm>(rows);
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        string q = SearchText?.Trim() ?? "";
        _filtered = Accounts.Where(a =>
            string.IsNullOrEmpty(q)
            || a.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase)
            || a.Email.Contains(q, StringComparison.OrdinalIgnoreCase)
            || (a.Model.AccountId?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
            .ToList();

        OnPropertyChanged(nameof(FilteredAccounts));
        OnPropertyChanged(nameof(TotalCount));
        OnPropertyChanged(nameof(HealthyCount));
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(HasFilteredResults));
        OnPropertyChanged(nameof(ShowNoFilterMatch));
    }
}
