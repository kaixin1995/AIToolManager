using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using AIToolManager.App.Services;
using Core.Accounts.AiToolSync;
using Core.Accounts.GoogleApi;
using Core.Accounts.OAuth;
using Core.Accounts.Quota;
using Core.Accounts.Storage;
using Core.Accounts.Switching;
using Core.Accounts.Warmup;
using Core.Common.Config;
using Core.Common.Logging;
using Core.Common.Tools;
using Core.Common.Utils;
using Core.Enhancement;
using Core.Enhancement.Injection;
using Core.Enhancement.Rpc;
using Core.Enhancement.Settings;
using Core.Proxy.Controller;
using Core.Proxy.Driver;
using Core.Proxy.Interop;
using Core.Proxy.Monitor;
using Core.Proxy.Stats;

namespace AIToolManager.App;

/// <summary>手动组合根：全局单例服务容器。</summary>
public static class AppServices
{
    public static AppConfig Config { get; private set; } = new();
    public static ConfigStore ConfigStore { get; private set; } = null!;
    public static AccountStore AccountStore { get; private set; } = null!;
    public static QuotaRefresher QuotaRefresher { get; private set; } = null!;
    public static SwitchService SwitchService { get; private set; } = null!;
    public static AioInterop Aio { get; private set; } = null!;
    public static NetFilterDriverService DriverService { get; private set; } = null!;
    public static ProxyConnectionTracker ConnectionTracker { get; private set; } = new();
    public static ProxyController Proxy { get; private set; } = null!;
    public static TrafficStatsService TrafficStats { get; private set; } = null!;
    public static TrafficHistoryStore TrafficHistory { get; private set; } = null!;
    public static AiToolSyncClient AiToolSyncClient { get; private set; } = null!;
    public static CodexLocalSwitchService CodexSwitcher { get; private set; } = null!;
    public static CodexUsageCollector CodexUsageCollector { get; private set; } = null!;
    public static GoogleAiToolSwitchService GoogleAiToolSwitcher { get; private set; } = null!;
    public static GoogleUsageCollector GoogleUsageCollector { get; private set; } = null!;
    public static CodexSyncBackgroundWorker CodexSyncWorker { get; private set; } = null!;
    public static AntigravityCliWarmupProvider AntigravityWarmupProvider { get; private set; } = null!;
    public static CodexWarmupProviderStub CodexWarmupProvider { get; private set; } = null!;
    public static QuotaWarmupScheduler WarmupScheduler { get; private set; } = null!;
    public static AiToolUpdateService ToolUpdates { get; private set; } = null!;

    // ---- Antigravity 增强（注入脚本 + 本地会话统计）----
    /// <summary>增强数据目录：settings.json、pricing.json、quota-samples.json、account-timeline.json 等。</summary>
    public static string EnhancementDataDirectory => Path.Combine(AppPaths.DataDirectory, "enhancement");
    /// <summary>外部热覆盖脚本目录：存在白名单脚本时免重新编译优先加载，清空即回退内置脚本。</summary>
    public static string EnhancementScriptOverrideDirectory => Path.Combine(EnhancementDataDirectory, "scripts-override");
    public static JsonFileEnhancementSettingsStore EnhancementSettings { get; private set; } = null!;
    public static EnhancementRpcDispatcher EnhancementRpc { get; private set; } = null!;
    /// <summary>注入宿主；增强关闭时为 null。</summary>
    public static EnhancementHost? EnhancementHost { get; private set; }
    public static EnhancementStatus EnhancementStatus { get; private set; } =
        new(EnhancementConnectionState.Disabled, "增强未启动", 0, "", "", InjectionBundle.Version);
    /// <summary>连接状态变化（在工作线程触发，界面需自行切回界面线程）。</summary>
    public static event Action<EnhancementStatus>? EnhancementStatusChanged;
    /// <summary>增强设置变化（无论来自本软件界面还是 Antigravity 内的设置页；可能在工作线程触发）。</summary>
    public static event Action<EnhancementSettings>? EnhancementSettingsChanged;
    /// <summary>曾成功接入过客户端主窗口，但随后调试端口消失（客户端自更新或外部重启）时触发一次。</summary>
    public static event Action<string>? EnhancementDebugPortLost;

    private static readonly SemaphoreSlim EnhancementRestartGate = new(1, 1);
    private static readonly object EnhancementSettingsSnapshotGate = new();
    private static readonly object BackgroundSaveGate = new();
    private static Task _backgroundSaveChain = Task.CompletedTask;
    private static EnhancementSettings? _lastEnhancementSettings;
    private static int _suppressHostSyncFromChangedEvent;
    private static int _lastAppliedRetentionDays = -1;

    /// <summary>仅供测试：把注入宿主指向固定的调试端口文件路径，免得测试碰到本机真实运行的 Antigravity。</summary>
    internal static string? EnhancementPortFileOverride { get; set; }
    /// <summary>仅供测试：把本地 Codex 目录指向临时目录，免得测试碰到本机真实的 ~/.codex。</summary>
    internal static string? CodexHomeOverride { get; set; }

    public static bool NativeBinariesPresent { get; private set; }
    public static event Action? ConfigSaved;

    public static void Initialize()
    {
        AppPaths.EnsureAll();
        AppLog.Initialize(AppPaths.LogsDirectory);
        if (!string.IsNullOrWhiteSpace(AppPaths.LastMigratedFromDirectory))
            AppLog.Info($"[migration] 已自动从旧目录 {AppPaths.LastMigratedFromDirectory} 无损迁移 {AppPaths.LastMigratedFileCount} 个文件到 {AppPaths.DataDirectory}（旧目录已保留备份）");
        AioInterop.EnsureNativeSearchPath();

        ConfigStore = new ConfigStore(AppPaths.DataDirectory);
        Config = ConfigStore.Load();
        Config.QuickLaunch ??= new QuickLaunchConfig();
        Config.QuickLaunch.EnsureInitialized();
        Config.QuotaWarmup ??= new QuotaWarmupConfig();
        Config.QuotaWarmup.EnsureNormalized();
        Config.ToolUpdates ??= new ToolUpdatesConfig();
        Config.ToolUpdates.EnsureNormalized();
        Config.AutoSwitch ??= new AutoSwitchConfig();
        Config.AutoSwitch.EnsureNormalized();
        Config.AiToolSync ??= new AiToolSyncConfig();
        bool generatedDeviceId = string.IsNullOrWhiteSpace(Config.AiToolSync.DeviceId);
        Config.AiToolSync.EnsureDeviceId();
        int retentionDays = Config.General.EffectiveDataRetentionDays;
        AppLog.ApplyRetention(AppPaths.LogsDirectory, retentionDays);

        // UA 覆写（同源校验失败自动回退基线）
        HubFingerprint.SetOverride(Config.UserAgent?.Override);

        AccountStore = new AccountStore(AppPaths.DataDirectory);
        QuotaRefresher = BuildRefresher();
        SwitchService = new SwitchService(AccountStore, Config, QuotaRefresher, AppPaths.DataDirectory);

        NativeBinariesPresent =
            File.Exists(AppPaths.RedirectorDllPath)
            && File.Exists(AppPaths.NfDriverSysPath)
            && File.Exists(AppPaths.NfApiDllPath);
        Aio = new AioInterop();
        DriverService = new NetFilterDriverService(AppPaths.NfDriverSysPath, Aio);
        ConnectionTracker = new ProxyConnectionTracker();
        ConnectionTracker.UpdateCustomBrands(Config.QuickLaunch);
        Proxy = new ProxyController(
            Aio,
            DriverService,
            connectionTracker: ConnectionTracker,
            preferredRelayPort: Config.Proxy.EffectiveLocalRelayPort);
        TrafficStats = new TrafficStatsService(Aio);
        TrafficHistory = new TrafficHistoryStore(AppPaths.DataDirectory);
        TrafficStats.DeltaSampled += (up, down) =>
            TrafficHistory.RecordDelta(CurrentActiveAccountEmail(), up, down, Config?.General?.EffectiveDataRetentionDays ?? 30);

        AiToolSyncClient = new AiToolSyncClient();
        CodexSwitcher = new CodexLocalSwitchService(AppPaths.DataDirectory, CodexHomeOverride);
        CodexUsageCollector = new CodexUsageCollector(AppPaths.DataDirectory, CodexSwitcher, CodexHomeOverride);
        GoogleAiToolSwitcher = new GoogleAiToolSwitchService(AppPaths.DataDirectory);
        GoogleUsageCollector = new GoogleUsageCollector(AppPaths.DataDirectory, GoogleAiToolSwitcher, ExportLocalGoogleUsageSamples);
        CodexSyncWorker = new CodexSyncBackgroundWorker(
            () => Config,
            _ => SaveConfigInBackground(),
            AiToolSyncClient,
            CodexSwitcher,
            CodexUsageCollector,
            GoogleUsageCollector);
        CodexSyncWorker.Start();

        AntigravityWarmupProvider = new AntigravityCliWarmupProvider(
            () => Config,
            AccountStore,
            () => QuotaRefresher,
            AiToolSyncClient,
            () => Config?.Proxy?.ForceHijackAppProxy != false
                  && Proxy?.State == ProxyState.Started
                  && Proxy.ActiveRelayPort is > 0
                ? Proxy.ActiveRelayPort
                : null,
            AppPaths.WarmupProfilesDirectory);
        CodexWarmupProvider = new CodexWarmupProviderStub();
        WarmupScheduler = new QuotaWarmupScheduler(
            () => Config,
            AntigravityWarmupProvider,
            AppPaths.WarmupStatePath,
            RefreshQuotaAfterWarmupAsync);
        WarmupScheduler.Start();

        ToolUpdates = new AiToolUpdateService(
            () => Config,
            SaveConfigInBackground,
            () => GoogleApiClientFactory.GetClient(GetSelfProxyOptions()),
            GetEffectiveToolProxyUrl,
            () =>
            {
                var ver = typeof(AppServices).Assembly.GetName().Version;
                if (ver is null) return "1.0.0.0";
                return ver.Revision > 0
                    ? $"{ver.Major}.{ver.Minor}.{ver.Build}.{ver.Revision}"
                    : $"{ver.Major}.{ver.Minor}.{ver.Build}";
            },
            downloadHttpClientFactory: () => GoogleApiClientFactory.GetDownloadClient(GetSelfProxyOptions()));
        ToolUpdates.StartBackgroundChecks();

        InitializeEnhancement();
        _lastAppliedRetentionDays = retentionDays;
        _ = Task.Run(() => ApplyDataRetentionPolicy(logSummary: false));

        // 切号会关闭并重新拉起客户端：拉起时沿用快速启动的参数规则，增强开启的话调试端口不会丢
        Core.Accounts.Switching.ProcessKiller.LaunchArgumentsProvider = ClientLauncherService.DebugPortArgumentsFor;
        // Codex 切号重启 MSIX 桌面端时，同样复用当前运行中的本地监控桥端口强接管，防止退回系统代理
        CodexLocalSwitchService.WindowsCodexDesktopController.HijackRelayPortProvider = () =>
            Config?.Proxy?.ForceHijackAppProxy != false
            && Proxy?.State == ProxyState.Started
            && Proxy.ActiveRelayPort is > 0
                ? Proxy.ActiveRelayPort
                : null;

        if (generatedDeviceId)
            SaveConfigInBackground();
    }

    private static void InitializeEnhancement()
    {
        try
        {
            EnhancementSettings = new JsonFileEnhancementSettingsStore(EnhancementDataDirectory);
            lock (EnhancementSettingsSnapshotGate)
                _lastEnhancementSettings = EnhancementSettings.Get();
            EnhancementSettings.Changed += () =>
            {
                EnhancementSettings current = EnhancementSettings.Get();
                EnhancementSettings? previousToSync = null;
                if (Volatile.Read(ref _suppressHostSyncFromChangedEvent) == 0)
                {
                    lock (EnhancementSettingsSnapshotGate)
                    {
                        if (_lastEnhancementSettings is null || !_lastEnhancementSettings.SameAs(current))
                        {
                            previousToSync = _lastEnhancementSettings;
                            _lastEnhancementSettings = current;
                        }
                    }
                }
                if (previousToSync is not null)
                {
                    _ = Task.Run(async () =>
                    {
                        try { await AfterEnhancementSettingsChangedAsync(previousToSync, current).ConfigureAwait(false); }
                        catch (Exception ex) { AppLog.Warn($"[enhancement] 响应设置变更失败：{ex.Message}"); }
                    });
                }
                try { EnhancementSettingsChanged?.Invoke(current); }
                catch (Exception ex) { AppLog.Warn($"[enhancement] 通知设置变化失败：{ex.Message}"); }
            };
            EnhancementRpc = new EnhancementRpcDispatcher(new EnhancementRpcOptions
            {
                Settings = EnhancementSettings,
                DataDirectory = EnhancementDataDirectory,
                ScriptOverrideDirectory = EnhancementScriptOverrideDirectory,
                KnownAccountCount = () =>
                {
                    try { return AccountStore?.ListAll().Count ?? 0; }
                    catch { return 0; }
                },
                RetentionDays = () => Config?.General?.EffectiveDataRetentionDays ?? 30,
                // 出站请求（价目页、上游发布、热更新脚本）沿用本软件的自身代理模式
                SendHttp = (request, ct) => GoogleApiClientFactory.GetClient(GetSelfProxyOptions())
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct),
            });
            _ = RestartEnhancementAsync();
        }
        catch (Exception ex)
        {
            // 增强是附加功能：初始化失败只记录日志，不影响账号与进程代理
            AppLog.Error($"[enhancement] 增强功能初始化失败：{ex.Message}", ex);
        }
    }

    /// <summary>本软件切号成功后，在后台线程同步写入增强模块的账号时间线，绝不因读账号库或写盘阻塞 UI 线程。</summary>
    public static void RecordSwitchedAccountForEnhancement(string? email)
    {
        if (string.IsNullOrWhiteSpace(email) || EnhancementRpc is null) return;
        string capturedEmail = email;
        var rpc = EnhancementRpc;
        var store = AccountStore;
        _ = Task.Run(() =>
        {
            try
            {
                int knownCount = store?.ListAll().Count ?? 0;
                rpc.Quota.RecordAccount(capturedEmail, null, knownCount);
            }
            catch (Exception ex)
            {
                AppLog.Debug($"[enhancement] 同步切号时间线失败：{ex.Message}");
            }
        });
    }

    /// <summary>按当前开关重建注入宿主：开启时启动轮询，关闭时让页面里的脚本实例自行清理并停止。</summary>
    public static async Task RestartEnhancementAsync()
    {
        await EnhancementRestartGate.WaitAsync().ConfigureAwait(false);
        try
        {
            EnhancementHost? previous = EnhancementHost;
            EnhancementHost = null;
            if (previous is not null)
            {
                try
                {
                    await previous.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"[enhancement] 停止旧的注入宿主超时或失败：{ex.Message}");
                }
            }

            string effectiveVersion = InjectionBundle.GetOverrideInfo(EnhancementScriptOverrideDirectory).EffectiveVersion;
            if (!EnhancementSettings.Get().Enabled)
            {
                SetEnhancementStatus(new EnhancementStatus(EnhancementConnectionState.Disabled, "增强已关闭", 0, "", "", effectiveVersion));
                return;
            }

            var host = new EnhancementHost(new EnhancementHostOptions
            {
                Settings = EnhancementSettings,
                Rpc = EnhancementRpc,
                PortFile = EnhancementPortFileOverride ?? Core.Enhancement.EnhancementPaths.DevToolsPortFile(),
                ScriptOverrideDirectory = EnhancementScriptOverrideDirectory,
            });
            host.StatusChanged += SetEnhancementStatus;
            host.DebugPortLostAfterConnect += reason =>
            {
                try { EnhancementDebugPortLost?.Invoke(reason); }
                catch (Exception ex) { AppLog.Warn($"[enhancement] 通知调试端口丢失失败：{ex.Message}"); }
            };
            EnhancementHost = host;
            host.Start();
            AppLog.Info($"[enhancement] 注入宿主已启动，脚本版本 {effectiveVersion}");
        }
        finally
        {
            EnhancementRestartGate.Release();
        }
    }

    private static void SetEnhancementStatus(EnhancementStatus status)
    {
        EnhancementStatus = status;
        try { EnhancementStatusChanged?.Invoke(status); }
        catch (Exception ex) { AppLog.Warn($"[enhancement] 通知状态变化失败：{ex.Message}"); }
    }

    /// <summary>修改一项增强设置并立即生效；值不合法时返回 false（设置保持不变）。</summary>
    public static async Task<bool> SetEnhancementSettingAsync(string key, JsonNode value) =>
        await SetEnhancementSettingsAsync([(key, value)]).ConfigureAwait(false);

    /// <summary>一次性写入多项设置（磁盘持久化全程在线程池执行，绝不阻塞 UI 线程）；任何一项不合法则整体不保存，返回 false。</summary>
    public static async Task<bool> SetEnhancementSettingsAsync(IEnumerable<(string Key, JsonNode Value)> patch)
    {
        if (EnhancementSettings is null || EnhancementRpc is null) return false;
        var changes = new JsonObject();
        foreach (var (key, value) in patch) changes[key] = value.DeepClone();
        var patchElement = JsonSerializer.SerializeToElement(changes);

        var (previous, next, error) = await Task.Run(() =>
        {
            EnhancementSettings prev = EnhancementSettings.Get();
            Interlocked.Increment(ref _suppressHostSyncFromChangedEvent);
            try
            {
                var updated = EnhancementSettings.SetPatch(patchElement, out string? err);
                if (updated is not null)
                {
                    lock (EnhancementSettingsSnapshotGate)
                        _lastEnhancementSettings = updated;
                }
                return (prev, updated, err);
            }
            finally
            {
                Interlocked.Decrement(ref _suppressHostSyncFromChangedEvent);
            }
        }).ConfigureAwait(false);

        if (next is null)
        {
            AppLog.Warn($"[enhancement] 设置未保存：{error}");
            return false;
        }
        await AfterEnhancementSettingsChangedAsync(previous, next).ConfigureAwait(false);
        return true;
    }

    private static async Task AfterEnhancementSettingsChangedAsync(EnhancementSettings previous, EnhancementSettings current)
    {
        if (previous.Enabled != current.Enabled)
        {
            await RestartEnhancementAsync().ConfigureAwait(false);
            return;
        }
        if (!current.Enabled || EnhancementHost is not { } host) return;

        // 这几项由页面里的适配器在启动时读取，之后不会随状态刷新重新应用；语言切换也要走页面自己的启动流程
        bool needsReinjection = previous.Language != current.Language
            || previous.ContextLimit != current.ContextLimit
            || previous.EfficientIO != current.EfficientIO
            || previous.StageUpdates != current.StageUpdates
            || previous.SidebarProjectLimit != current.SidebarProjectLimit;
        if (needsReinjection) await host.ReinjectAllAsync().ConfigureAwait(false);
    }

    /// <summary>解析当前活动 Antigravity 账号邮箱（用于分账号流量明细与日志归属）。</summary>
    public static string? CurrentActiveAccountEmail()
    {
        try
        {
            var id = Config?.Switch?.CurrentClassicAccountId
                ?? Config?.Switch?.CurrentIdeAccountId
                ?? Config?.Switch?.CurrentAgyAccountId;
            if (!string.IsNullOrWhiteSpace(id))
            {
                var matched = AccountStore?.ListAll().FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(matched?.Email)) return matched.Email;
            }
            var accounts = EnhancementRpc?.Quota.Accounts();
            if (accounts is { Count: > 0 }) return accounts[0];
        }
        catch { /* ignore */ }
        return null;
    }

    /// <summary>统一按配置保留天数（默认 30 天）清理过期的运行日志、代理流量明细与额度/时间线历史。</summary>
    public static (int LogsDeleted, int TrafficDeleted, int QuotaDeleted) ApplyDataRetentionPolicy(bool logSummary = false)
    {
        int days = Config.General?.EffectiveDataRetentionDays ?? 30;
        int logs = 0, traffic = 0, quota = 0;
        try { logs = AppLog.ApplyRetention(AppPaths.LogsDirectory, days); } catch { }
        try { traffic = TrafficHistory?.Prune(days) ?? 0; } catch { }
        try { quota = EnhancementRpc?.PruneRetentionData(days) ?? 0; } catch { }
        if (logSummary || logs > 0 || traffic > 0 || quota > 0)
            AppLog.Info($"[retention] 已执行数据保留清理（周期 {days} 天）：清理日志 {logs} 个、流量记录 {traffic} 条、额度/时间线 {quota} 条");
        return (logs, traffic, quota);
    }

    /// <summary>配置热更新（代理设置变化后重建配额刷新器并通知订阅者）。</summary>
    public static void OnConfigSaved()
    {
        Config.QuickLaunch ??= new QuickLaunchConfig();
        Config.QuickLaunch.EnsureInitialized();
        ConnectionTracker?.UpdateCustomBrands(Config.QuickLaunch);
        HubFingerprint.SetOverride(Config.UserAgent?.Override);
        int days = Config.General?.EffectiveDataRetentionDays ?? 30;
        if (Interlocked.Exchange(ref _lastAppliedRetentionDays, days) != days)
            _ = Task.Run(() => ApplyDataRetentionPolicy(logSummary: false));
        QuotaRefresher = BuildRefresher();
        SwitchService = new SwitchService(AccountStore, Config, QuotaRefresher, AppPaths.DataDirectory);
        try { ConfigSaved?.Invoke(); } catch { /* ignore */ }
    }

    public static void SaveConfig()
    {
        ConfigStore.Save(Config);
        OnConfigSaved();
    }

    /// <summary>
    /// 非阻塞保存配置：在调用线程以微秒级完成 JSON 快照序列化并立即触发内存热更新，
    /// 随后把真正的磁盘原子写入（含 Windows Defender 扫描开销）排入串行后台队列，彻底杜绝点击开关/主题/规则时 UI 掉帧。
    /// </summary>
    public static void SaveConfigInBackground()
    {
        if (ConfigStore is null || Config is null) return;
        string json = ConfigStore.Serialize(Config);
        OnConfigSaved();
        lock (BackgroundSaveGate)
        {
            _backgroundSaveChain = _backgroundSaveChain.ContinueWith(_ =>
            {
                try { ConfigStore.SaveJson(json); }
                catch (Exception ex) { AppLog.Warn($"后台保存配置失败：{ex.Message}"); }
            }, TaskScheduler.Default);
        }
    }

    /// <summary>等待排队中的后台配置写入全部落盘（供优雅退出前收尾使用）。</summary>
    public static void FlushPendingConfigSaves(int timeoutMs = 1500)
    {
        Task pending;
        lock (BackgroundSaveGate) pending = _backgroundSaveChain;
        try { pending.Wait(timeoutMs); } catch { /* ignore */ }
    }

    /// <summary>获取当前本程序自身（OAuth 登录与配额刷新）的出站代理选项。</summary>
    public static OutboundProxyOptions GetSelfProxyOptions() =>
        OutboundProxyOptions.FromConfig(Config?.Proxy);

    /// <summary>切换本程序自身出站代理模式（system | upstream | direct）并立即持久化与热生效。</summary>
    public static void SetSelfProxyMode(string mode)
    {
        Config.Proxy.SetSelfProxyMode(mode);
        SaveConfigInBackground();
    }

    /// <summary>构建遵循 SelfProxyMode 配置的 OAuth 客户端。</summary>
    public static OAuthService BuildOAuthService() => new(GetSelfProxyOptions());

    /// <summary>退出前统一释放代理、统计定时器与 HTTP 连接池（带超时保护，绝不卡死退出）。</summary>
    public static void ShutdownAll(int proxyStopTimeoutMs = 3000)
    {
        // 退出前让页面里的脚本实例自行清理，否则页面的调用会一直等到超时
        EnhancementHost? enhancement = EnhancementHost;
        EnhancementHost = null;
        if (enhancement is not null)
        {
            try
            {
                var disposeTask = Task.Run(() => enhancement.DisposeAsync().AsTask());
                if (!disposeTask.Wait(4000))
                    AppLog.Warn("停止增强宿主超过 4000ms，继续退出流程");
            }
            catch (Exception ex) { AppLog.Warn($"退出停止增强宿主异常：{ex.Message}"); }
        }

        try { ToolUpdates?.Dispose(); } catch { }
        try { WarmupScheduler?.Dispose(); } catch { }
        try { CodexSyncWorker?.Dispose(); } catch { }
        try { TrafficStats?.Dispose(); } catch { }
        try { TrafficHistory?.Flush(Config?.General?.EffectiveDataRetentionDays ?? 30); } catch { }
        FlushPendingConfigSaves(1500);

        if (Proxy is not null && Proxy.State != ProxyState.Stopped)
        {
            try
            {
                var stopTask = Task.Run(() =>
                {
                    try { Proxy.Stop(); }
                    catch (Exception ex) { AppLog.Warn($"退出停止代理异常：{ex.Message}"); }
                });
                if (!stopTask.Wait(proxyStopTimeoutMs))
                    AppLog.Warn($"停止进程代理超过 {proxyStopTimeoutMs}ms，继续退出流程");
            }
            catch { /* ignore */ }
        }

        try { GoogleApiClientFactory.Shutdown(); } catch { }
    }

    private static IReadOnlyList<LocalGoogleRequestSample> ExportLocalGoogleUsageSamples(DateTimeOffset minTimestampUtc, bool forceRefresh)
    {
        var rpc = EnhancementRpc;
        if (rpc is null) return Array.Empty<LocalGoogleRequestSample>();
        var raw = rpc.ExportRequestSamplesSince(minTimestampUtc, forceRefresh);
        if (raw.Count == 0) return Array.Empty<LocalGoogleRequestSample>();
        var list = new List<LocalGoogleRequestSample>(raw.Count);
        foreach (var s in raw)
        {
            list.Add(new LocalGoogleRequestSample(
                s.EventKey,
                s.ConversationId,
                s.Model,
                s.Status,
                s.ErrorMessage,
                s.InputTokens,
                s.CachedTokens,
                s.OutputTokens,
                s.FirstTokenLatencyMs,
                s.TotalDurationMs,
                s.RequestedAtUtc));
        }
        return list;
    }

    private static async Task RefreshQuotaAfterWarmupAsync(WarmupAccountCandidate candidate, CancellationToken ct)
    {
        if (candidate.IsAiToolManaged)
        {
            var sync = Config?.AiToolSync;
            string? token = SyncTokenProtector.Unprotect(sync?.ProtectedSyncToken);
            if (sync is null || !sync.Enabled || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(sync.BaseUrl))
                return;
            await AiToolSyncClient.RefreshGoogleQuotaAsync(sync.BaseUrl, token, sync.ClientId, candidate.Id, ct).ConfigureAwait(false);
            return;
        }

        var local = await Task.Run(() => AccountStore.GetById(candidate.Id), ct).ConfigureAwait(false);
        if (local is null) return;
        await QuotaRefresher.RefreshWithAutoRetryAsync(
            local, acc => Task.Run(() => AccountStore.Save(acc), ct)).ConfigureAwait(false);
    }

    private static string? GetEffectiveToolProxyUrl()
    {
        if (Proxy?.State == ProxyState.Started && Proxy.ActiveRelayPort is int port && port > 0)
            return $"http://127.0.0.1:{port}";

        if (Config?.Proxy?.EffectiveSelfProxyMode == SelfProxyModes.Upstream
            && Config.Proxy.Upstream is { Port: > 0 } up
            && !string.IsNullOrWhiteSpace(up.Host))
        {
            string auth = !string.IsNullOrWhiteSpace(up.Username)
                ? $"{Uri.EscapeDataString(up.Username)}:{Uri.EscapeDataString(up.Password ?? "")}@"
                : "";
            string scheme = string.Equals(up.Type, "http", StringComparison.OrdinalIgnoreCase) ? "http" : "socks5";
            return $"{scheme}://{auth}{up.Host}:{up.Port}";
        }
        return null;
    }

    private static QuotaRefresher BuildRefresher() => new(GetSelfProxyOptions());
}
