using Core.Common.Config;
using Core.Common.Logging;

namespace Core.Accounts.AiToolSync;

public sealed record CodexSyncWorkerStatus(
    bool Enabled,
    int PendingUsageCount,
    int TotalUploadedCount,
    DateTimeOffset? LastUsageSyncAt,
    DateTimeOffset? LastRotationCheckAt,
    string? LastError,
    int GooglePendingUsageCount = 0,
    int GoogleTotalUploadedCount = 0,
    DateTimeOffset? LastGoogleUsageSyncAt = null);

/// <summary>
/// 后台守护器（每 30 秒周期运行 + 支持手动立即同步）：
/// 1. 监测 ~/.codex/auth.json 是否被本地 Codex 客户端主动轮换了 refresh_token / access_token，
///    若有变化立即加密签名回推给 AI-Tool（遇到 409 冲突说明服务端已更新，则拉取服务端最新凭据覆写本地）；
/// 2. 增量采集 ~/.codex/sessions 下的官方调用日志并分批幂等上传至 AI-Tool，离线时本地持久化队列不丢数据；
/// 3. 增量采集本机 Antigravity (Google) 会话调用日志并分批幂等上传至 AI-Tool（可选开启）。
/// </summary>
public sealed class CodexSyncBackgroundWorker : IDisposable
{
    private readonly Func<AppConfig> _getConfig;
    private readonly Action<AppConfig>? _saveConfig;
    private readonly AiToolSyncClient _client;
    private readonly CodexLocalSwitchService _switcher;
    private readonly CodexUsageCollector _collector;
    private readonly GoogleUsageCollector? _googleCollector;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private CancellationTokenSource? _cts;
    private Task? _loopTask;

    private int _totalUploaded;
    private int _googleTotalUploaded;
    private DateTimeOffset? _lastUsageSyncAt;
    private DateTimeOffset? _lastGoogleUsageSyncAt;
    private DateTimeOffset? _lastRotationCheckAt;
    private string? _lastError;

    public event Action<CodexSyncWorkerStatus>? StatusChanged;

    public CodexSyncBackgroundWorker(
        Func<AppConfig> getConfig,
        Action<AppConfig>? saveConfig,
        AiToolSyncClient client,
        CodexLocalSwitchService switcher,
        CodexUsageCollector collector,
        GoogleUsageCollector? googleCollector = null)
    {
        _getConfig = getConfig;
        _saveConfig = saveConfig;
        _client = client;
        _switcher = switcher;
        _collector = collector;
        _googleCollector = googleCollector;
    }

    public CodexSyncWorkerStatus GetStatus()
    {
        var cfg = _getConfig().AiToolSync;
        return new CodexSyncWorkerStatus(
            Enabled: cfg?.Enabled == true,
            PendingUsageCount: _collector.PendingCount,
            TotalUploadedCount: Volatile.Read(ref _totalUploaded),
            LastUsageSyncAt: _lastUsageSyncAt,
            LastRotationCheckAt: _lastRotationCheckAt,
            LastError: _lastError,
            GooglePendingUsageCount: _googleCollector?.PendingCount ?? 0,
            GoogleTotalUploadedCount: Volatile.Read(ref _googleTotalUploaded),
            LastGoogleUsageSyncAt: _lastGoogleUsageSyncAt);
    }

    public void Start()
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        _loopTask = Task.Run(() => LoopAsync(_cts.Token));
    }

    public Task<(int Uploaded, int Pending, string? Error)> RunSyncOnceAsync(CancellationToken ct = default)
        => RunSyncOnceAsync(forceRefreshSources: false, ct);

    public async Task<(int Uploaded, int Pending, string? Error)> RunSyncOnceAsync(bool forceRefreshSources, CancellationToken ct = default)
    {
        int TotalPending() => _collector.PendingCount + (_googleCollector?.PendingCount ?? 0);

        if (!await _runGate.WaitAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false))
            return (0, TotalPending(), "已有同步任务在执行中");
        try
        {
            var cfg = _getConfig();
            var sync = cfg.AiToolSync;
            if (sync is null || !sync.Enabled)
                return (0, TotalPending(), null);

            string? token = SyncTokenProtector.Unprotect(sync.ProtectedSyncToken);
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(sync.BaseUrl))
                return (0, TotalPending(), null);

            var errors = new List<string>();
            if (sync.AutoReportCredentialRotation)
            {
                try
                {
                    await CheckAndReportLocalRotationAsync(cfg, sync, token, ct).ConfigureAwait(false);
                    _lastRotationCheckAt = DateTimeOffset.UtcNow;
                }
                catch (Exception ex)
                {
                    errors.Add($"Codex 轮换回推：{ex.Message}");
                    AppLog.Warn($"[codex-sync] 检测本地轮换回推失败：{ex.Message}");
                }
            }

            int uploadedThisRun = 0;
            if (sync.AutoUploadCodexUsage)
            {
                try
                {
                    _collector.CollectNewEvents();
                    while (!ct.IsCancellationRequested)
                    {
                        var batch = _collector.PeekPendingBatch(100);
                        if (batch.Count == 0) break;

                        var res = await _client.UploadCodexUsageLogsAsync(sync.BaseUrl, token, sync.ClientId, batch, ct).ConfigureAwait(false);
                        _collector.AcknowledgeUploaded(batch.Select(e => e.EventKey));
                        uploadedThisRun += res.Inserted;
                        Interlocked.Add(ref _totalUploaded, res.Inserted);
                        _lastUsageSyncAt = DateTimeOffset.UtcNow;
                        if (res.Inserted > 0)
                            AppLog.Info($"[codex-usage] 已回传 {res.Inserted} 条本地 Codex 调用日志至 AI-Tool（去重 {res.Duplicates} 条）");

                        if (batch.Count < 100) break;
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"Codex 日志：{ex.Message}");
                    AppLog.Warn($"[codex-usage] 回传调用日志失败（已暂存待重试）：{ex.Message}");
                }
            }

            if (_googleCollector is not null && sync.AutoUploadGoogleUsage)
            {
                try
                {
                    _googleCollector.CollectNewEvents(forceRefreshSources);
                    while (!ct.IsCancellationRequested)
                    {
                        var batch = _googleCollector.PeekPendingBatch(100);
                        if (batch.Count == 0) break;

                        var res = await _client.UploadGoogleUsageLogsAsync(sync.BaseUrl, token, sync.ClientId, batch, ct).ConfigureAwait(false);
                        _googleCollector.AcknowledgeUploaded(batch.Select(e => e.EventKey));
                        uploadedThisRun += res.Inserted;
                        Interlocked.Add(ref _googleTotalUploaded, res.Inserted);
                        _lastGoogleUsageSyncAt = DateTimeOffset.UtcNow;
                        if (res.Inserted > 0)
                            AppLog.Info($"[google-usage] 已回传 {res.Inserted} 条本机 Antigravity 调用日志至 AI-Tool（去重 {res.Duplicates} 条）");

                        if (batch.Count < 100) break;
                    }
                }
                catch (Exception ex)
                {
                    errors.Add($"Antigravity 日志：{ex.Message}");
                    AppLog.Warn($"[google-usage] 回传 Antigravity 调用日志失败（已暂存待重试）：{ex.Message}");
                }
            }

            string? err = errors.Count > 0 ? string.Join("；", errors) : null;
            _lastError = err;
            StatusChanged?.Invoke(GetStatus());
            return (uploadedThisRun, TotalPending(), err);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task CheckAndReportLocalRotationAsync(AppConfig cfg, AiToolSyncConfig sync, string token, CancellationToken ct)
    {
        var active = _switcher.GetLatestTimelineEntry();
        if (active is null || string.IsNullOrWhiteSpace(active.AiToolAccountId)) return;

        var localAuth = _switcher.ReadCurrentAuth();
        if (localAuth?.Tokens is null || string.IsNullOrWhiteSpace(localAuth.Tokens.AccessToken)) return;

        // 核验 workspace 一致性，避免用户手动切了未托管账号被误回推
        if (!string.IsNullOrWhiteSpace(active.WorkspaceAccountId)
            && !string.IsNullOrWhiteSpace(localAuth.Tokens.AccountId)
            && !string.Equals(active.WorkspaceAccountId, localAuth.Tokens.AccountId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        bool accessChanged = !string.Equals(localAuth.Tokens.AccessToken, active.LastKnownAccessToken, StringComparison.Ordinal);
        bool refreshChanged = !string.IsNullOrWhiteSpace(localAuth.Tokens.RefreshToken)
            && !string.Equals(localAuth.Tokens.RefreshToken, active.LastKnownRefreshToken, StringComparison.Ordinal);
        if (!accessChanged && !refreshChanged) return;

        try
        {
            var res = await _client.ReportCodexCredentialAsync(
                sync.BaseUrl, token, sync.ClientId, active.AiToolAccountId,
                active.LastKnownRefreshToken,
                localAuth.Tokens.AccessToken,
                localAuth.Tokens.RefreshToken,
                localAuth.Tokens.IdToken,
                localAuth.LastRefresh,
                ct).ConfigureAwait(false);
            _switcher.UpdateLastKnownTokens(active.AiToolAccountId, localAuth.Tokens.AccessToken, localAuth.Tokens.RefreshToken);
            if (res.Updated)
                AppLog.Info($"[codex-sync] 检测到本地 Codex 刷新了令牌，已安全回推至 AI-Tool (accountId={active.AiToolAccountId})");
        }
        catch (AiToolSyncException ex) when (ex.StatusCode == 409 && string.Equals(ex.ErrorCode, "credential_conflict", StringComparison.OrdinalIgnoreCase))
        {
            // AI-Tool 服务端在此期间已抢先刷新：从服务端拉取权威最新凭据覆盖本地 ~/.codex/auth.json
            AppLog.Warn($"[codex-sync] 检测到服务端凭据已更新（409 冲突），自动从 AI-Tool 拉取权威最新凭据覆盖本地…");
            var fresh = await _client.LeaseCodexCredentialAsync(
                sync.BaseUrl, token, sync.ClientId, active.AiToolAccountId,
                forceRefresh: false,
                deviceId: sync.EnsureDeviceId(),
                deviceName: sync.EffectiveDeviceName,
                forceTakeover: false,
                ct: ct).ConfigureAwait(false);
            await _switcher.ApplyLeaseAsync(fresh, cfg, ensureOfficialConfig: false, restartRunningDesktopIfNeeded: false, ct).ConfigureAwait(false);
            _saveConfig?.Invoke(cfg);
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        // 启动后稍等 8 秒再做首次扫描，避免抢占启动期 I/O
        try { await Task.Delay(TimeSpan.FromSeconds(8), ct).ConfigureAwait(false); } catch { return; }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                // UsageDashboard 内部已按单会话 .db / .db-wal 的修改时间与长度做增量缓存，
                // 开启 forceRefreshSources=true 几乎零开销且避免与 30s 外层整库缓存撞车造成长达 60s 的上报延迟。
                await RunSyncOnceAsync(forceRefreshSources: true, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                AppLog.Debug($"[codex-sync] 后台同步异常：{ex.Message}");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _loopTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
        _cts?.Dispose();
        _cts = null;
        _runGate.Dispose();
    }
}
