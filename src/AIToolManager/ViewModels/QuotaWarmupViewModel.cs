using System.Collections.ObjectModel;
using System.Windows;
using AIToolManager.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.Warmup;
using Core.Common.Config;
using Core.Common.Logging;

namespace AIToolManager.App.ViewModels;

public sealed partial class WarmupCandidateRowVm : ObservableObject
{
    public WarmupAccountCandidate Model { get; }
    private readonly Action<string, bool> _selectionChanged;

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private string _lastWarmupText = "尚未唤醒";
    [ObservableProperty] private string _lastWarmupTooltip = "";
    [ObservableProperty] private bool _lastWarmupFailed;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSkippedInCurrentScope))]
    [NotifyPropertyChangedFor(nameof(EligibilityDotTooltip))]
    private bool _isEligibleInCurrentScope;

    public WarmupCandidateRowVm(
        WarmupAccountCandidate model,
        bool isSelected,
        bool isEligibleInCurrentScope,
        WarmupAccountTrackState? track,
        Action<string, bool> selectionChanged)
    {
        Model = model;
        _isSelected = isSelected;
        _isEligibleInCurrentScope = isEligibleInCurrentScope;
        _selectionChanged = selectionChanged;
        ApplyTrackState(track);
    }

    partial void OnIsSelectedChanged(bool value) => _selectionChanged(Model.Id, value);

    public string Id => Model.Id;
    public string DisplayName => Model.DisplayName;
    public string Email => Model.Email;
    public string PlanTier => Model.PlanTier;
    public bool IsHealthy => Model.IsHealthy;
    public bool IsSkippedInCurrentScope => !IsEligibleInCurrentScope;

    public string EligibilityDotTooltip => !Model.IsHealthy
        ? $"已跳过：{Model.StatusNote}"
        : IsEligibleInCurrentScope
            ? "当前范围已纳入自动唤醒"
            : "当前范围已跳过此账号";

    public string IsolationBadgeText => Model.IsAiToolManaged
        ? (Model.IsProxyActiveInAiTool ? "代理池运行中" : "桌面独占")
        : "本地账号";

    public string IsolationBadgeKind => !Model.IsHealthy ? "error"
        : (Model.IsAiToolManaged && Model.IsProxyActiveInAiTool) ? "warning"
        : "success";

    public string IsolationTooltip => !Model.IsHealthy
        ? $"账号当前状态：{Model.StatusNote}"
        : Model.IsAiToolManaged
            ? (Model.IsProxyActiveInAiTool
                ? "该账号在 AI-Tool 代理池启用中，默认「桌面独占」策略会自动跳过以防双 IP 并发"
                : "该账号已在 AI-Tool 停用代理调度，唤醒请求使用 exclusiveDesktop=false 租约且隔离 CLI 凭证")
            : "本地独立模式账号，唤醒通过文件令牌隔离运行，不修改桌面版登录状态";

    public string QuotaSummaryText
    {
        get
        {
            var pool = Model.GeminiPool;
            var parts = new List<string>(2);
            if (pool.HasWeeklyData && pool.WeeklyRemainingPct is { } w) parts.Add($"周余 {w}%");
            if (pool.HasFiveHourData && pool.FiveHourRemainingPct is { } h) parts.Add($"5H余 {h}%");
            return parts.Count > 0 ? string.Join(" · ", parts) : "暂无额度数据";
        }
    }

    public string ResetHintText
    {
        get
        {
            var pool = Model.GeminiPool;
            var target = pool.WeeklyResetUtc ?? pool.FiveHourResetUtc;
            if (target is null) return "";
            var delta = target.Value - DateTimeOffset.UtcNow;
            if (delta <= TimeSpan.Zero) return "已到重置时间";
            if (delta.TotalDays >= 1) return $"{(int)delta.TotalDays}天{delta.Hours}小时后重置";
            if (delta.TotalHours >= 1) return $"{(int)delta.TotalHours}小时{delta.Minutes}分后重置";
            return $"{Math.Max(1, (int)Math.Ceiling(delta.TotalMinutes))}分钟后重置";
        }
    }

    public void ApplyTrackState(WarmupAccountTrackState? track)
    {
        if (track?.LastWarmupUtc is not { } at)
        {
            LastWarmupText = "尚未唤醒";
            LastWarmupFailed = false;
            LastWarmupTooltip = "";
            return;
        }

        string ok = track.LastWarmupSuccess == true ? "成功" : "失败";
        LastWarmupFailed = track.LastWarmupSuccess == false;
        LastWarmupText = $"{at.ToLocalTime():MM-dd HH:mm} · {ok}";
        LastWarmupTooltip = track.LastWarmupSuccess == true
            ? $"触发：{track.LastTriggerReason} · 模型：{track.LastWarmupModel}"
            : $"触发：{track.LastTriggerReason} · 模型：{track.LastWarmupModel}\n错误：{track.LastWarmupError}";
    }
}

public sealed class WarmupHistoryRowVm
{
    public WarmupHistoryEntry Model { get; }

    public WarmupHistoryRowVm(WarmupHistoryEntry model) => Model = model;

    public string TimeText => Model.TimestampUtc.ToLocalTime().ToString("MM-dd HH:mm:ss");
    public string AccountName => string.IsNullOrWhiteSpace(Model.AccountDisplayName) ? Model.Email : Model.AccountDisplayName;
    public string TriggerReason => Model.TriggerReason;
    public string ModelName => Model.Model;
    public bool Success => Model.Success;
    public string StatusText => Model.Success ? "成功" : "失败";
    public string DurationText => Model.DurationMs > 0 ? $"{Model.DurationMs / 1000.0:0.0}s" : "—";
    public string DetailText => Model.Success
        ? (string.IsNullOrWhiteSpace(Model.ResponsePreview) ? "已完成" : Model.ResponsePreview)
        : (string.IsNullOrWhiteSpace(Model.ErrorMessage) ? "执行失败" : Model.ErrorMessage);
    public string TooltipText => $"提示词：{Model.Prompt}\n结果：{DetailText}";
}

public partial class QuotaWarmupViewModel : ObservableObject, IDisposable
{
    private readonly Action<WarmupSchedulerStatus>? _statusHandler;
    private readonly Action? _historyHandler;
    private readonly HashSet<string> _selectedAccountIds = new(StringComparer.OrdinalIgnoreCase);
    private int _disposed;
    private bool _suppressAutoSave;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAntigravitySubTab))]
    [NotifyPropertyChangedFor(nameof(IsCodexSubTab))]
    private string _activeSubTab = "antigravity"; // antigravity | codex

    public bool IsAntigravitySubTab => string.Equals(ActiveSubTab, "antigravity", StringComparison.OrdinalIgnoreCase);
    public bool IsCodexSubTab => string.Equals(ActiveSubTab, "codex", StringComparison.OrdinalIgnoreCase);

    // ---- 核心配置（即时自动保存） ----
    [ObservableProperty] private bool _enabled;
    [ObservableProperty] private string _targetModel = AntigravityWarmupConfig.DefaultTargetModel;
    [ObservableProperty] private bool _isCustomModelInputOpen;
    [ObservableProperty] private string _customModelInput = "";
    [ObservableProperty] private bool _triggerOnWeeklyReset = true;
    [ObservableProperty] private bool _triggerOnFiveHourReset;
    [ObservableProperty] private bool _enableIntervalPolling = true;
    [ObservableProperty] private int _intervalMinutes = 270;
    [ObservableProperty] private int _jitterMinutes = 10;
    [ObservableProperty] private bool _intervalOnlyWhenResetOrFull;
    [ObservableProperty] private bool _enableScheduledTimes;
    [ObservableProperty] private string _scheduledTimes = AntigravityWarmupConfig.DefaultScheduledTimes;
    [ObservableProperty] private string _accountScope = AntigravityWarmupConfig.ScopeDesktopOnly;
    [ObservableProperty] private int _cooldownMinutes = 60;
    [ObservableProperty] private int _accountStaggerSeconds = 10;
    [ObservableProperty] private int _requestTimeoutSeconds = 90;
    [ObservableProperty] private bool _refreshQuotaAfterWarmup = true;

    public bool IsScopeDesktopOnly => string.Equals(AccountScope, AntigravityWarmupConfig.ScopeDesktopOnly, StringComparison.OrdinalIgnoreCase);
    public bool IsScopeSelected => string.Equals(AccountScope, AntigravityWarmupConfig.ScopeSelected, StringComparison.OrdinalIgnoreCase);
    public bool IsScopeAll => string.Equals(AccountScope, AntigravityWarmupConfig.ScopeAll, StringComparison.OrdinalIgnoreCase);

    public string IntervalPresetKey => (IntervalMinutes, JitterMinutes) switch
    {
        (270, 10) => "270:10",
        (300, 10) => "300:10",
        (720, 15) => "720:15",
        (1440, 20) => "1440:20",
        _ => "custom",
    };

    // ---- 实时状态 ----
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _isExecuting;
    [ObservableProperty] private string _statusHeadline = "后台唤醒未启用";
    [ObservableProperty] private string _statusSummary = "尚未执行";
    [ObservableProperty] private string _nextRunText = "未排期";
    [ObservableProperty] private string _statsText = "成功 0 · 失败 0";
    [ObservableProperty] private string _cliPathText = "检测中…";
    [ObservableProperty] private string _cliStatusShortText = "检测 agy CLI…";
    [ObservableProperty] private bool _isCliDetected;

    public ObservableCollection<string> AvailableModels { get; } = new(AntigravityCliWarmupProvider.BuiltinFallbackModels);
    public ObservableCollection<WarmupCandidateRowVm> Candidates { get; } = new();
    public ObservableCollection<WarmupHistoryRowVm> History { get; } = new();

    public bool HasCandidates => Candidates.Count > 0;
    public bool HasNoCandidates => Candidates.Count == 0;
    public bool HasHistory => History.Count > 0;
    public bool HasNoHistory => History.Count == 0;
    public int EligibleCount => Candidates.Count(c => c.IsEligibleInCurrentScope);
    public int SelectedCount => _selectedAccountIds.Count;
    public string EligibleSummaryText => $"本轮命中 {EligibleCount}/{Candidates.Count}";

    public Func<Task>? StartProxyHandler { get; set; }
    public event Action<string>? Toast;

    public QuotaWarmupViewModel()
    {
        LoadConfigToFields();
        RefreshCliPath();

        if (AppServices.WarmupScheduler is { } scheduler)
        {
            _statusHandler = st =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is not null && !dispatcher.HasShutdownStarted)
                    _ = dispatcher.BeginInvoke(() => ApplySchedulerStatus(st));
                else
                    ApplySchedulerStatus(st);
            };
            _historyHandler = () =>
            {
                if (Volatile.Read(ref _disposed) != 0) return;
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is not null && !dispatcher.HasShutdownStarted)
                    _ = dispatcher.BeginInvoke(ReloadHistory);
                else
                    ReloadHistory();
            };
            scheduler.StatusChanged += _statusHandler;
            scheduler.HistoryUpdated += _historyHandler;
            ApplySchedulerStatus(scheduler.GetStatus());
            ReloadHistory();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        if (AppServices.WarmupScheduler is { } scheduler)
        {
            if (_statusHandler is not null) scheduler.StatusChanged -= _statusHandler;
            if (_historyHandler is not null) scheduler.HistoryUpdated -= _historyHandler;
        }
    }

    private void EnsureModelInAvailableList(string modelId)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return;
        if (!AvailableModels.Any(m => string.Equals(m, modelId, StringComparison.OrdinalIgnoreCase)))
            AvailableModels.Insert(0, modelId);
    }

    public void LoadConfigToFields()
    {
        _suppressAutoSave = true;
        try
        {
            var cfg = AppServices.Config?.QuotaWarmup?.Antigravity ?? new AntigravityWarmupConfig();
            cfg.EnsureNormalized();

            EnsureModelInAvailableList(cfg.TargetModel);

            Enabled = cfg.Enabled;
            // 始终引用 AvailableModels 中的同一实例，保证 ComboBox SelectedItem 精确匹配回显
            TargetModel = AvailableModels.First(m => string.Equals(m, cfg.TargetModel, StringComparison.OrdinalIgnoreCase));
            TriggerOnWeeklyReset = cfg.TriggerOnWeeklyReset;
            TriggerOnFiveHourReset = cfg.TriggerOnFiveHourReset;
            EnableIntervalPolling = cfg.EnableIntervalPolling;
            IntervalMinutes = cfg.IntervalMinutes;
            JitterMinutes = cfg.JitterMinutes;
            IntervalOnlyWhenResetOrFull = cfg.IntervalOnlyWhenResetOrFull;
            EnableScheduledTimes = cfg.EnableScheduledTimes;
            ScheduledTimes = cfg.ScheduledTimes;
            AccountScope = cfg.AccountScope;
            CooldownMinutes = cfg.CooldownMinutes;
            AccountStaggerSeconds = cfg.AccountStaggerSeconds;
            RequestTimeoutSeconds = cfg.RequestTimeoutSeconds;
            RefreshQuotaAfterWarmup = cfg.RefreshQuotaAfterWarmup;

            _selectedAccountIds.Clear();
            foreach (var id in cfg.SelectedAccountIds)
                _selectedAccountIds.Add(id);

            RecomputeCandidateEligibility();
        }
        finally
        {
            _suppressAutoSave = false;
        }
    }

    private void AutoSaveIfReady()
    {
        if (_suppressAutoSave) return;
        SaveFieldsToConfig(notifyToast: false);
    }

    private void SaveFieldsToConfig(bool notifyToast)
    {
        if (AppServices.Config is null) return;
        AppServices.Config.QuotaWarmup ??= new QuotaWarmupConfig();
        var cfg = AppServices.Config.QuotaWarmup.Antigravity;

        bool recalculateInterval = cfg.Enabled != Enabled
            || cfg.EnableIntervalPolling != EnableIntervalPolling
            || cfg.IntervalMinutes != IntervalMinutes
            || cfg.JitterMinutes != JitterMinutes;

        cfg.Enabled = Enabled;
        cfg.TargetModel = string.IsNullOrWhiteSpace(TargetModel)
            ? AntigravityWarmupConfig.DefaultTargetModel
            : TargetModel.Trim();
        cfg.TriggerOnWeeklyReset = TriggerOnWeeklyReset;
        cfg.TriggerOnFiveHourReset = TriggerOnFiveHourReset;
        cfg.EnableIntervalPolling = EnableIntervalPolling;
        cfg.IntervalMinutes = IntervalMinutes;
        cfg.JitterMinutes = JitterMinutes;
        cfg.IntervalOnlyWhenResetOrFull = IntervalOnlyWhenResetOrFull;
        cfg.EnableScheduledTimes = EnableScheduledTimes;
        cfg.ScheduledTimes = ScheduledTimes?.Trim() ?? "";
        cfg.AccountScope = AccountScope;
        cfg.SelectedAccountIds = _selectedAccountIds.ToList();
        cfg.CooldownMinutes = CooldownMinutes;
        cfg.AccountStaggerSeconds = AccountStaggerSeconds;
        cfg.RequestTimeoutSeconds = RequestTimeoutSeconds;
        cfg.RefreshQuotaAfterWarmup = RefreshQuotaAfterWarmup;
        cfg.EnsureNormalized();

        // 回填归一化后的值（若输入越界自动钳制）
        LoadConfigToFields();

        AppServices.SaveConfigInBackground();
        AppServices.WarmupScheduler?.OnConfigUpdated(recalculateInterval);

        if (notifyToast)
            Toast?.Invoke(cfg.Enabled
                ? $"已保存唤醒配置（模型：{cfg.TargetModel}，周期：{cfg.IntervalMinutes}~{cfg.IntervalMinutes + cfg.JitterMinutes}m）"
                : "已保存唤醒配置（后台自动唤醒已关闭）");
    }

    partial void OnEnabledChanged(bool value) => AutoSaveIfReady();
    partial void OnTargetModelChanged(string value)
    {
        if (_suppressAutoSave) return;
        if (string.IsNullOrWhiteSpace(value)) return;
        AutoSaveIfReady();
    }
    partial void OnTriggerOnWeeklyResetChanged(bool value) => AutoSaveIfReady();
    partial void OnTriggerOnFiveHourResetChanged(bool value) => AutoSaveIfReady();
    partial void OnEnableIntervalPollingChanged(bool value) => AutoSaveIfReady();
    partial void OnIntervalMinutesChanged(int value)
    {
        OnPropertyChanged(nameof(IntervalPresetKey));
        AutoSaveIfReady();
    }
    partial void OnJitterMinutesChanged(int value)
    {
        OnPropertyChanged(nameof(IntervalPresetKey));
        AutoSaveIfReady();
    }
    partial void OnIntervalOnlyWhenResetOrFullChanged(bool value) => AutoSaveIfReady();
    partial void OnEnableScheduledTimesChanged(bool value) => AutoSaveIfReady();
    partial void OnScheduledTimesChanged(string value) => AutoSaveIfReady();
    partial void OnAccountScopeChanged(string value)
    {
        OnPropertyChanged(nameof(IsScopeDesktopOnly));
        OnPropertyChanged(nameof(IsScopeSelected));
        OnPropertyChanged(nameof(IsScopeAll));
        RecomputeCandidateEligibility();
        AutoSaveIfReady();
    }
    partial void OnCooldownMinutesChanged(int value) => AutoSaveIfReady();
    partial void OnAccountStaggerSecondsChanged(int value) => AutoSaveIfReady();
    partial void OnRequestTimeoutSecondsChanged(int value) => AutoSaveIfReady();
    partial void OnRefreshQuotaAfterWarmupChanged(bool value) => AutoSaveIfReady();

    private void RefreshCliPath()
    {
        var provider = AppServices.AntigravityWarmupProvider;
        if (provider is null)
        {
            IsCliDetected = false;
            CliStatusShortText = "未初始化";
            CliPathText = "未初始化";
            return;
        }

        _ = Task.Run(() =>
        {
            string? exe = null;
            try { exe = provider.ResolveAgyExecutablePath(); } catch { }
            if (Volatile.Read(ref _disposed) != 0) return;

            void Apply()
            {
                IsCliDetected = !string.IsNullOrWhiteSpace(exe);
                CliStatusShortText = IsCliDetected ? "agy CLI 已就绪" : "未找到 agy CLI";
                CliPathText = IsCliDetected ? exe! : "未检测到 agy.exe（请在「进程代理」页手动指定路径）";
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.HasShutdownStarted)
                _ = dispatcher.BeginInvoke(Apply);
            else
                Apply();
        });
    }

    private void ApplySchedulerStatus(WarmupSchedulerStatus st)
    {
        IsExecuting = st.IsExecuting;
        StatusHeadline = st.IsExecuting
            ? $"正在唤醒：{st.CurrentAccountLabel}"
            : (st.IsEnabled ? "后台自动唤醒已开启" : "后台自动唤醒未开启");
        StatusSummary = string.IsNullOrWhiteSpace(st.LastSummary) ? "尚未执行" : st.LastSummary;
        NextRunText = st.NextIntervalRunUtc is { } next
            ? next.ToLocalTime().ToString("MM-dd HH:mm")
            : "未排期";
        StatsText = $"成功 {st.TotalSuccessCount} · 失败 {st.TotalFailureCount}";
    }

    private void ReloadHistory()
    {
        History.Clear();
        var entries = AppServices.WarmupScheduler?.GetHistorySnapshot() ?? Array.Empty<WarmupHistoryEntry>();
        foreach (var entry in entries.Take(80))
            History.Add(new WarmupHistoryRowVm(entry));
        OnPropertyChanged(nameof(HasHistory));
        OnPropertyChanged(nameof(HasNoHistory));
    }

    private void RecomputeCandidateEligibility()
    {
        foreach (var row in Candidates)
        {
            row.IsEligibleInCurrentScope = WarmupPolicyEvaluator.IsAccountEligibleByScope(
                row.Model, AccountScope, _selectedAccountIds);
        }
        OnPropertyChanged(nameof(EligibleCount));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(EligibleSummaryText));
    }

    private void OnCandidateSelectionChanged(string accountId, bool selected)
    {
        if (selected) _selectedAccountIds.Add(accountId);
        else _selectedAccountIds.Remove(accountId);
        RecomputeCandidateEligibility();
        AutoSaveIfReady();
    }

    [RelayCommand]
    private void SwitchSubTab(string tab)
    {
        ActiveSubTab = string.Equals(tab, "codex", StringComparison.OrdinalIgnoreCase)
            ? "codex"
            : "antigravity";
    }

    [RelayCommand]
    private void SetAccountScope(string scope)
    {
        AccountScope = scope?.Trim().ToLowerInvariant() switch
        {
            AntigravityWarmupConfig.ScopeSelected => AntigravityWarmupConfig.ScopeSelected,
            AntigravityWarmupConfig.ScopeAll => AntigravityWarmupConfig.ScopeAll,
            _ => AntigravityWarmupConfig.ScopeDesktopOnly,
        };
    }

    [RelayCommand]
    private void ApplyIntervalPreset(string preset)
    {
        var parts = (preset ?? "").Split(':');
        if (parts.Length == 2
            && int.TryParse(parts[0], out int interval)
            && int.TryParse(parts[1], out int jitter))
        {
            _suppressAutoSave = true;
            try
            {
                IntervalMinutes = interval;
                JitterMinutes = jitter;
                EnableIntervalPolling = true;
            }
            finally
            {
                _suppressAutoSave = false;
            }
            AutoSaveIfReady();
        }
    }

    [RelayCommand]
    private void ToggleCustomModelInput()
    {
        IsCustomModelInputOpen = !IsCustomModelInputOpen;
        if (IsCustomModelInputOpen)
            CustomModelInput = TargetModel;
    }

    [RelayCommand]
    private void ApplyCustomModel()
    {
        var trimmed = CustomModelInput?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(trimmed)) return;
        EnsureModelInAvailableList(trimmed);
        TargetModel = AvailableModels.First(m => string.Equals(m, trimmed, StringComparison.OrdinalIgnoreCase));
        IsCustomModelInputOpen = false;
        Toast?.Invoke($"已切换目标模型为：{TargetModel}");
    }

    [RelayCommand]
    public void SaveConfig() => SaveFieldsToConfig(notifyToast: true);

    [RelayCommand]
    public async Task RefreshCandidatesAsync()
    {
        if (AppServices.AntigravityWarmupProvider is null || IsBusy) return;
        IsBusy = true;
        try
        {
            await RefreshCandidatesCoreAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[warmup] 刷新候选账号失败：{ex.Message}");
            Toast?.Invoke($"刷新候选账号失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RefreshCandidatesCoreAsync()
    {
        if (AppServices.AntigravityWarmupProvider is null) return;
        RefreshCliPath();
        var list = await AppServices.AntigravityWarmupProvider.ListCandidatesAsync();
        var scheduler = AppServices.WarmupScheduler;
        Candidates.Clear();
        foreach (var c in list)
        {
            bool selected = _selectedAccountIds.Contains(c.Id);
            bool eligible = WarmupPolicyEvaluator.IsAccountEligibleByScope(c, AccountScope, _selectedAccountIds);
            var track = scheduler?.GetTrackState(c);
            Candidates.Add(new WarmupCandidateRowVm(c, selected, eligible, track, OnCandidateSelectionChanged));
        }
        OnPropertyChanged(nameof(HasCandidates));
        OnPropertyChanged(nameof(HasNoCandidates));
        OnPropertyChanged(nameof(EligibleCount));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(EligibleSummaryText));
        ReloadHistory();
        if (scheduler is not null)
            ApplySchedulerStatus(scheduler.GetStatus());
    }

    [RelayCommand]
    public async Task DetectModelsAsync()
    {
        if (AppServices.AntigravityWarmupProvider is null || IsBusy) return;
        IsBusy = true;
        try
        {
            var models = await AppServices.AntigravityWarmupProvider.DiscoverModelsAsync();
            if (models.Count > 0)
            {
                string keep = string.IsNullOrWhiteSpace(TargetModel)
                    ? AntigravityWarmupConfig.DefaultTargetModel
                    : TargetModel.Trim();
                bool prevSuppress = _suppressAutoSave;
                _suppressAutoSave = true;
                try
                {
                    AvailableModels.Clear();
                    foreach (var m in models)
                        AvailableModels.Add(m);
                    EnsureModelInAvailableList(keep);
                    TargetModel = AvailableModels.First(x => string.Equals(x, keep, StringComparison.OrdinalIgnoreCase));
                }
                finally
                {
                    _suppressAutoSave = prevSuppress;
                }
                Toast?.Invoke($"已识别 {models.Count} 个可用 agy 模型");
            }
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"探测模型失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task RunRoundNowAsync()
    {
        if (AppServices.WarmupScheduler is null || IsBusy || IsExecuting) return;
        SaveFieldsToConfig(notifyToast: false);
        IsBusy = true;
        try
        {
            var (executed, ok, fail) = await AppServices.WarmupScheduler.RunRoundNowAsync();
            if (executed == 0)
                Toast?.Invoke("当前范围下没有可唤醒的健康账号");
            else
                Toast?.Invoke(fail == 0
                    ? $"整轮唤醒完成：共 {ok} 个账号全部成功"
                    : $"整轮唤醒完成：成功 {ok}，失败 {fail}");
            await RefreshCandidatesCoreAsync();
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"执行整轮唤醒失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task RunSingleAccountAsync(WarmupCandidateRowVm? row)
    {
        if (row is null || AppServices.WarmupScheduler is null || IsBusy || IsExecuting) return;
        SaveFieldsToConfig(notifyToast: false);
        IsBusy = true;
        try
        {
            var res = await AppServices.WarmupScheduler.RunSingleAccountNowAsync(row.Id);
            var track = AppServices.WarmupScheduler.GetTrackState(row.Model);
            row.ApplyTrackState(track);
            ReloadHistory();

            Toast?.Invoke(res.Success
                ? $"{row.DisplayName} 唤醒成功（{res.DurationMs}ms）：{res.ResponsePreview}"
                : $"{row.DisplayName} 唤醒失败：{res.ErrorMessage}");
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"单次唤醒失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task OpenIsolatedCliAsync(WarmupCandidateRowVm? row)
    {
        if (row is null || AppServices.AntigravityWarmupProvider is null || IsBusy) return;
        IsBusy = true;
        try
        {
            var (spec, err) = await AppServices.AntigravityWarmupProvider.PrepareInteractiveCliLaunchAsync(
                row.Model, string.IsNullOrWhiteSpace(TargetModel) ? null : TargetModel.Trim());
            if (spec is null)
            {
                Toast?.Invoke(err ?? "无法准备隔离 CLI 环境");
                return;
            }

            await ClientLauncherService.LaunchIsolatedAgyCliAsync(
                spec,
                StartProxyHandler ?? (() => Task.CompletedTask),
                msg => Toast?.Invoke(msg));
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"打开独立 CLI 失败：{ex.Message}");
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public void ClearHistory()
    {
        AppServices.WarmupScheduler?.ClearHistory();
        ReloadHistory();
        Toast?.Invoke("已清空唤醒记录");
    }
}
