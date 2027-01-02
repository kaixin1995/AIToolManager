using System.Text.Json;
using Core.Common.Config;
using Core.Common.Io;
using Core.Common.Logging;

namespace Core.Accounts.Warmup;

/// <summary>
/// 后台账号定时唤醒（额度预热）调度器：
/// - 支持周/5H 重置边界自动检测、周期轮询（默认 4h30~4h40m 随机抖动）、每日固定定时点；
/// - 串行执行（SemaphoreSlim(1,1)），多账号之间自动错峰；
/// - 持久化观测基线、下次轮询时间与最近 200 条执行历史到 warmup-state.json。
/// </summary>
public sealed class QuotaWarmupScheduler : IDisposable
{
    private const int MaxHistoryEntries = 200;

    private readonly Func<AppConfig> _configProvider;
    private readonly IWarmupProvider _antigravityProvider;
    private readonly string _statePath;
    private readonly Func<WarmupAccountCandidate, CancellationToken, Task>? _postWarmupQuotaRefresh;
    private readonly TimeSpan _startupGrace;
    private readonly TimeSpan _tickInterval;
    private readonly Func<DateTimeOffset> _nowUtc;
    private readonly Func<string>? _promptGenerator;

    private readonly object _stateGate = new();
    private readonly SemaphoreSlim _executionGate = new(1, 1);
    private WarmupPersistedState _state = new();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    private volatile bool _isRunning;
    private volatile bool _isExecuting;
    private string _currentAccountLabel = "";
    private DateTimeOffset? _lastTickUtc;
    private string _lastSummary = "尚未执行";

    public event Action<WarmupSchedulerStatus>? StatusChanged;
    public event Action? HistoryUpdated;

    public QuotaWarmupScheduler(
        Func<AppConfig> configProvider,
        IWarmupProvider antigravityProvider,
        string statePath,
        Func<WarmupAccountCandidate, CancellationToken, Task>? postWarmupQuotaRefresh = null,
        TimeSpan? startupGrace = null,
        TimeSpan? tickInterval = null,
        Func<DateTimeOffset>? nowUtc = null,
        Func<string>? promptGenerator = null)
    {
        _configProvider = configProvider;
        _antigravityProvider = antigravityProvider;
        _statePath = statePath;
        _postWarmupQuotaRefresh = postWarmupQuotaRefresh;
        _startupGrace = startupGrace ?? TimeSpan.FromSeconds(25);
        _tickInterval = tickInterval ?? TimeSpan.FromSeconds(60);
        _nowUtc = nowUtc ?? (() => DateTimeOffset.UtcNow);
        _promptGenerator = promptGenerator;

        LoadState();
    }

    public void Start()
    {
        if (_loopTask is not null) return;
        _cts = new CancellationTokenSource();
        _isRunning = true;
        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token));
        NotifyStatusChanged();
    }

    public void Dispose()
    {
        _isRunning = false;
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { _loopTask?.Wait(TimeSpan.FromSeconds(3)); } catch { }
            cts.Dispose();
        }
        _loopTask = null;
        _executionGate.Dispose();
    }

    public WarmupSchedulerStatus GetStatus()
    {
        var cfg = GetNormalizedConfig();
        lock (_stateGate)
        {
            int totalOk = _state.Accounts.Values.Sum(a => a.TotalSuccessCount);
            int totalFail = _state.Accounts.Values.Sum(a => a.TotalFailureCount);
            return new WarmupSchedulerStatus(
                IsEnabled: cfg.Enabled,
                IsRunning: _isRunning,
                IsExecuting: _isExecuting,
                CurrentAccountLabel: _currentAccountLabel,
                LastTickUtc: _lastTickUtc,
                NextIntervalRunUtc: (cfg.Enabled && cfg.EnableIntervalPolling) ? _state.NextIntervalRunUtc : null,
                LastRoundRunUtc: _state.LastRoundRunUtc,
                LastSummary: _lastSummary,
                TotalSuccessCount: totalOk,
                TotalFailureCount: totalFail);
        }
    }

    public IReadOnlyList<WarmupHistoryEntry> GetHistorySnapshot()
    {
        lock (_stateGate)
            return _state.History.ToList();
    }

    public WarmupAccountTrackState? GetTrackState(WarmupAccountCandidate candidate)
    {
        lock (_stateGate)
        {
            if (!_state.Accounts.TryGetValue(candidate.StateKey, out var st))
                return null;
            return new WarmupAccountTrackState
            {
                HasBaseline = st.HasBaseline,
                LastWeeklyResetUtc = st.LastWeeklyResetUtc,
                LastFiveHourResetUtc = st.LastFiveHourResetUtc,
                LastWeeklyRemainingPct = st.LastWeeklyRemainingPct,
                LastFiveHourRemainingPct = st.LastFiveHourRemainingPct,
                LastWarmupUtc = st.LastWarmupUtc,
                LastWarmupSuccess = st.LastWarmupSuccess,
                LastWarmupModel = st.LastWarmupModel,
                LastWarmupError = st.LastWarmupError,
                LastTriggerReason = st.LastTriggerReason,
                TotalSuccessCount = st.TotalSuccessCount,
                TotalFailureCount = st.TotalFailureCount,
            };
        }
    }

    public void ClearHistory()
    {
        lock (_stateGate)
        {
            _state.History.Clear();
            SaveStateLocked();
        }
        HistoryUpdated?.Invoke();
        NotifyStatusChanged();
    }

    public void OnConfigUpdated(bool recalculateInterval = false)
    {
        var cfg = GetNormalizedConfig();
        var nowUtc = _nowUtc();
        lock (_stateGate)
        {
            if (!cfg.Enabled || !cfg.EnableIntervalPolling)
            {
                if (_state.NextIntervalRunUtc is not null)
                {
                    _state.NextIntervalRunUtc = null;
                    SaveStateLocked();
                }
            }
            else
            {
                var maxAllowed = nowUtc.AddMinutes(cfg.IntervalMinutes + cfg.JitterMinutes);
                if (recalculateInterval || _state.NextIntervalRunUtc is null || _state.NextIntervalRunUtc > maxAllowed)
                {
                    _state.NextIntervalRunUtc = WarmupPolicyEvaluator.ComputeNextIntervalRunUtc(
                        nowUtc, cfg.IntervalMinutes, cfg.JitterMinutes);
                    SaveStateLocked();
                }
            }
        }
        NotifyStatusChanged();
    }

    /// <summary>执行一次自动调度检查（公开供单元测试确定性驱动）。</summary>
    public async Task<(int Executed, int Succeeded, int Failed)> TickAsync(CancellationToken ct = default)
    {
        var cfg = GetNormalizedConfig();
        var nowUtc = _nowUtc();
        _lastTickUtc = nowUtc;

        if (!cfg.Enabled)
        {
            NotifyStatusChanged();
            return (0, 0, 0);
        }

        if (!await _executionGate.WaitAsync(0, ct).ConfigureAwait(false))
            return (0, 0, 0);

        try
        {
            var candidates = await _antigravityProvider.ListCandidatesAsync(ct).ConfigureAwait(false);
            var eligible = candidates
                .Where(c => WarmupPolicyEvaluator.IsAccountEligibleByScope(c, cfg.AccountScope, cfg.SelectedAccountIds))
                .ToList();

            bool intervalDue = false;
            if (cfg.EnableIntervalPolling)
            {
                DateTimeOffset? nextRun;
                lock (_stateGate)
                {
                    if (_state.NextIntervalRunUtc is null)
                    {
                        _state.NextIntervalRunUtc = WarmupPolicyEvaluator.ComputeNextIntervalRunUtc(
                            nowUtc, cfg.IntervalMinutes, cfg.JitterMinutes);
                        SaveStateLocked();
                    }
                    nextRun = _state.NextIntervalRunUtc;
                }
                intervalDue = WarmupPolicyEvaluator.ShouldRunIntervalNow(nowUtc, nextRun);
            }

            string? dueSlot = null;
            if (cfg.EnableScheduledTimes)
            {
                string? lastSlot;
                lock (_stateGate) lastSlot = _state.LastScheduledSlotKey;
                dueSlot = WarmupPolicyEvaluator.FindDueScheduleSlot(
                    nowUtc.ToLocalTime(), cfg.ScheduledTimes, lastSlot);
            }

            var plan = new List<(WarmupAccountCandidate Candidate, WarmupTriggerReason Reason)>();
            bool stateDirty = false;

            foreach (var candidate in eligible)
            {
                var pool = candidate.GetPoolSnapshot(cfg.TargetModel);
                WarmupTriggerReason? resetTrigger = null;
                lock (_stateGate)
                {
                    var track = GetOrCreateTrackLocked(candidate.StateKey);
                    if (cfg.TriggerOnWeeklyReset || cfg.TriggerOnFiveHourReset)
                    {
                        resetTrigger = WarmupPolicyEvaluator.EvaluateQuotaResetTrigger(
                            pool, track, cfg, nowUtc, out bool changed);
                        if (changed) stateDirty = true;
                    }
                }

                if (resetTrigger.HasValue)
                {
                    plan.Add((candidate, resetTrigger.Value));
                }
                else if (dueSlot is not null)
                {
                    plan.Add((candidate, WarmupTriggerReason.ScheduledTime));
                }
                else if (intervalDue)
                {
                    if (!cfg.IntervalOnlyWhenResetOrFull || WarmupPolicyEvaluator.IsPoolResetOrFull(pool))
                        plan.Add((candidate, WarmupTriggerReason.IntervalPolling));
                }
            }

            // 即使本轮无人需唤醒，也推进周期/定时槽与基线，防止空跑高频重复检测
            lock (_stateGate)
            {
                if (intervalDue)
                {
                    _state.NextIntervalRunUtc = WarmupPolicyEvaluator.ComputeNextIntervalRunUtc(
                        nowUtc, cfg.IntervalMinutes, cfg.JitterMinutes);
                    stateDirty = true;
                }
                if (dueSlot is not null)
                {
                    _state.LastScheduledSlotKey = dueSlot;
                    stateDirty = true;
                }
                if (stateDirty)
                    SaveStateLocked();
            }

            if (plan.Count == 0)
            {
                NotifyStatusChanged();
                return (0, 0, 0);
            }

            return await ExecutePlanLockedAsync(plan, cfg, ct).ConfigureAwait(false);
        }
        finally
        {
            _executionGate.Release();
        }
    }

    public async Task<(int Executed, int Succeeded, int Failed)> RunRoundNowAsync(CancellationToken ct = default)
    {
        var cfg = GetNormalizedConfig();
        await _executionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var candidates = await _antigravityProvider.ListCandidatesAsync(ct).ConfigureAwait(false);
            var eligible = candidates
                .Where(c => WarmupPolicyEvaluator.IsAccountEligibleByScope(c, cfg.AccountScope, cfg.SelectedAccountIds))
                .ToList();

            if (eligible.Count == 0)
            {
                _lastSummary = "当前范围下没有可唤醒的健康账号";
                NotifyStatusChanged();
                return (0, 0, 0);
            }

            var plan = eligible.Select(c => (c, WarmupTriggerReason.ManualRound)).ToList();
            return await ExecutePlanLockedAsync(plan, cfg, ct).ConfigureAwait(false);
        }
        finally
        {
            _executionGate.Release();
        }
    }

    public async Task<WarmupExecutionResult> RunSingleAccountNowAsync(string accountId, CancellationToken ct = default)
    {
        var cfg = GetNormalizedConfig();
        await _executionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var candidates = await _antigravityProvider.ListCandidatesAsync(ct).ConfigureAwait(false);
            var candidate = candidates.FirstOrDefault(c => string.Equals(c.Id, accountId, StringComparison.OrdinalIgnoreCase));
            if (candidate is null)
            {
                return new WarmupExecutionResult(false, "", "", 0, null, "未找到指定账号");
            }

            return await ExecuteSingleLockedAsync(candidate, WarmupTriggerReason.ManualSingle, cfg, ct).ConfigureAwait(false);
        }
        finally
        {
            _executionGate.Release();
        }
    }

    private async Task<(int Executed, int Succeeded, int Failed)> ExecutePlanLockedAsync(
        List<(WarmupAccountCandidate Candidate, WarmupTriggerReason Reason)> plan,
        AntigravityWarmupConfig cfg,
        CancellationToken ct)
    {
        int ok = 0, fail = 0;
        for (int i = 0; i < plan.Count; i++)
        {
            if (ct.IsCancellationRequested) break;
            if (i > 0 && cfg.AccountStaggerSeconds > 0)
            {
                try { await Task.Delay(TimeSpan.FromSeconds(cfg.AccountStaggerSeconds), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }

            var (candidate, reason) = plan[i];
            var res = await ExecuteSingleLockedAsync(candidate, reason, cfg, ct).ConfigureAwait(false);
            if (res.Success) ok++;
            else fail++;
        }

        lock (_stateGate)
        {
            _state.LastRoundRunUtc = _nowUtc();
            SaveStateLocked();
        }

        _lastSummary = $"本轮完成 {ok + fail} 个账号：成功 {ok}，失败 {fail}";
        NotifyStatusChanged();
        return (ok + fail, ok, fail);
    }

    private async Task<WarmupExecutionResult> ExecuteSingleLockedAsync(
        WarmupAccountCandidate candidate,
        WarmupTriggerReason reason,
        AntigravityWarmupConfig cfg,
        CancellationToken ct)
    {
        _isExecuting = true;
        _currentAccountLabel = candidate.DisplayName;
        NotifyStatusChanged();

        try
        {
            string prompt = _promptGenerator?.Invoke() ?? WarmupPromptGenerator.GenerateArithmeticPrompt();
            var result = await _antigravityProvider.ExecuteWarmupAsync(
                candidate, cfg.TargetModel, prompt, cfg.RequestTimeoutSeconds, ct).ConfigureAwait(false);

            var nowUtc = _nowUtc();
            lock (_stateGate)
            {
                var track = GetOrCreateTrackLocked(candidate.StateKey);
                track.LastWarmupUtc = nowUtc;
                track.LastWarmupSuccess = result.Success;
                track.LastWarmupModel = cfg.TargetModel;
                track.LastWarmupError = result.ErrorMessage;
                track.LastTriggerReason = WarmupTriggerLabels.ToDisplay(reason);
                if (result.Success) track.TotalSuccessCount++;
                else track.TotalFailureCount++;

                _state.History.Insert(0, new WarmupHistoryEntry
                {
                    TimestampUtc = nowUtc,
                    Provider = candidate.Provider.ToString(),
                    AccountId = candidate.Id,
                    AccountDisplayName = candidate.DisplayName,
                    Email = candidate.Email,
                    TriggerReason = WarmupTriggerLabels.ToDisplay(reason),
                    Model = cfg.TargetModel,
                    Prompt = result.Prompt,
                    Success = result.Success,
                    DurationMs = result.DurationMs,
                    ResponsePreview = result.ResponsePreview,
                    ErrorMessage = result.ErrorMessage ?? "",
                });

                if (_state.History.Count > MaxHistoryEntries)
                    _state.History.RemoveRange(MaxHistoryEntries, _state.History.Count - MaxHistoryEntries);

                SaveStateLocked();
            }

            _lastSummary = result.Success
                ? $"{candidate.DisplayName} 唤醒成功（{result.DurationMs}ms）：{result.ResponsePreview}"
                : $"{candidate.DisplayName} 唤醒失败：{result.ErrorMessage}";

            HistoryUpdated?.Invoke();

            if (result.Success && cfg.RefreshQuotaAfterWarmup && _postWarmupQuotaRefresh is not null)
            {
                var refreshCb = _postWarmupQuotaRefresh;
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                        await refreshCb(candidate, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Debug($"[warmup] 唤醒后刷新额度失败（{candidate.DisplayName}）：{ex.Message}");
                    }
                }, CancellationToken.None);
            }

            return result;
        }
        finally
        {
            _isExecuting = false;
            _currentAccountLabel = "";
            NotifyStatusChanged();
        }
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            if (_startupGrace > TimeSpan.Zero)
                await Task.Delay(_startupGrace, ct).ConfigureAwait(false);

            try { await TickAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { AppLog.Warn($"[warmup] 调度检查异常：{ex.Message}"); }

            using var timer = new PeriodicTimer(_tickInterval);
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try { await TickAsync(ct).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) { AppLog.Warn($"[warmup] 调度检查异常：{ex.Message}"); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 正常退出
        }
    }

    private AntigravityWarmupConfig GetNormalizedConfig()
    {
        var cfg = _configProvider();
        cfg.QuotaWarmup ??= new QuotaWarmupConfig();
        cfg.QuotaWarmup.EnsureNormalized();
        return cfg.QuotaWarmup.Antigravity;
    }

    private WarmupAccountTrackState GetOrCreateTrackLocked(string key)
    {
        if (!_state.Accounts.TryGetValue(key, out var st))
        {
            st = new WarmupAccountTrackState();
            _state.Accounts[key] = st;
        }
        return st;
    }

    private void LoadState()
    {
        lock (_stateGate)
        {
            try
            {
                if (!File.Exists(_statePath))
                {
                    _state = new WarmupPersistedState();
                    return;
                }
                var raw = File.ReadAllText(_statePath);
                _state = JsonSerializer.Deserialize<WarmupPersistedState>(raw, JsonOpts.Default) ?? new WarmupPersistedState();
                _state.Accounts ??= new Dictionary<string, WarmupAccountTrackState>(StringComparer.OrdinalIgnoreCase);
                _state.History ??= new List<WarmupHistoryEntry>();
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[warmup] 读取状态文件失败，已重置：{ex.Message}");
                _state = new WarmupPersistedState();
            }
        }
    }

    private void SaveStateLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_statePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            AtomicFile.WriteJson(_statePath, _state, JsonOpts.Default);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[warmup] 保存状态文件失败：{ex.Message}");
        }
    }

    private void NotifyStatusChanged()
    {
        try { StatusChanged?.Invoke(GetStatus()); }
        catch { /* ignore */ }
    }
}
