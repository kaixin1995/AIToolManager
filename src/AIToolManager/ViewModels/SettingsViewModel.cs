using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Core.Accounts.AiToolSync;
using Core.Accounts.GoogleApi;
using Core.Common.Config;

namespace AIToolManager.App.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDark))]
    [NotifyPropertyChangedFor(nameof(IsLight))]
    private string _theme = "dark";

    [ObservableProperty] private bool _autoRefreshEnabled = true;
    [ObservableProperty] private string _refreshIntervalMinutes = "5";
    [ObservableProperty] private string _refreshConcurrency = "5";
    [ObservableProperty] private string _refreshSlideDelayMs = "200";
    [ObservableProperty] private bool _autoSwitchEnabled;
    [ObservableProperty] private string _autoSwitch5hThresholdPct = "15";
    [ObservableProperty] private string _autoSwitchWeeklyThresholdPct = "10";
    [ObservableProperty] private string _autoSwitchMinTargetPct = "30";
    [ObservableProperty] private string _autoSwitchCooldownMinutes = "10";
    [ObservableProperty] private bool _autoSwitchAllowTakeoverProxyPool;
    private bool _suppressAutoSwitchSave;
    [ObservableProperty] private bool _autoStart;
    [ObservableProperty] private bool _quietStart;
    [ObservableProperty] private bool _autoStartProxy;
    [ObservableProperty] private bool _autoRestartOnHotSwitchFail = true;
    [ObservableProperty] private string _dataRetentionDays = "30";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSelfSystem))]
    [NotifyPropertyChangedFor(nameof(IsSelfUpstream))]
    [NotifyPropertyChangedFor(nameof(IsSelfDirect))]
    private string _selfProxyMode = SelfProxyModes.System;

    [ObservableProperty] private string _selfRouteSummaryText = "";
    [ObservableProperty] private string _ideExecutable = "";
    [ObservableProperty] private string _cliExecutable = "";
    [ObservableProperty] private string _classicExecutable = "";
    [ObservableProperty] private string _dataDirectory = "";
    [ObservableProperty] private string _dataStorageModeLabel = "程序根目录 data";
    [ObservableProperty] private string _dataMigrationNotice = "";
    [ObservableProperty] private string _legacyDataDirectoryHint = "";
    [ObservableProperty] private bool _hasLegacyDataDirectory;
    [ObservableProperty] private string _userAgentOverride = "";
    [ObservableProperty] private string _baselineUserAgent = HubFingerprint.Baseline();

    // ---- AI-Tool 安全同步设置（Codex / 后续 Google 凭据租约 + 本地调用日志回传）----
    [ObservableProperty] private bool _aiToolSyncEnabled;
    [ObservableProperty] private string _aiToolBaseUrl = AiToolSyncConfig.DefaultBaseUrl;
    [ObservableProperty] private string _aiToolSyncTokenInput = "";
    [ObservableProperty] private string _aiToolStoredTokenMask = "尚未配置同步令牌";
    [ObservableProperty] private bool _aiToolHasStoredToken;
    [ObservableProperty] private bool _aiToolAutoUploadUsage = true;
    [ObservableProperty] private bool _aiToolAutoReportRotation = true;
    [ObservableProperty] private bool _aiToolAutoRestartDesktop = true;
    [ObservableProperty] private bool _aiToolExclusiveDesktopGoogle = true;
    [ObservableProperty] private bool _aiToolAutoUploadGoogleUsage = true;
    [ObservableProperty] private string _aiToolSyncStatusText = "未测试";
    [ObservableProperty] private bool _isTestingAiTool;

    public event Action<string>? Toast;
    public event Action<string>? ThemeChanged;

    public ToolUpdatesViewModel ToolUpdates { get; } = new();

    public SettingsViewModel()
    {
        ToolUpdates.Toast += msg => Toast?.Invoke(msg);
    }

    public bool IsDark => !string.Equals(Theme, "light", StringComparison.OrdinalIgnoreCase);
    public bool IsLight => string.Equals(Theme, "light", StringComparison.OrdinalIgnoreCase);
    public bool IsSelfSystem => string.Equals(SelfProxyMode, SelfProxyModes.System, StringComparison.OrdinalIgnoreCase);
    public bool IsSelfUpstream => string.Equals(SelfProxyMode, SelfProxyModes.Upstream, StringComparison.OrdinalIgnoreCase);
    public bool IsSelfDirect => string.Equals(SelfProxyMode, SelfProxyModes.Direct, StringComparison.OrdinalIgnoreCase);

    public void SyncThemeFromConfig()
    {
        Theme = string.Equals(AppServices.Config?.Theme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
    }

    public void SyncProxyFromConfig()
    {
        if (AppServices.Config is null) return;
        SelfProxyMode = AppServices.Config.Proxy.EffectiveSelfProxyMode;
        SelfRouteSummaryText = AppServices.GetSelfProxyOptions().DescribeEffectiveRoute().SummaryText;
    }

    public void SyncAutoRefreshFromConfig()
    {
        if (AppServices.Config is null) return;
        AutoRefreshEnabled = AppServices.Config.AutoRefresh.Enabled;
        RefreshIntervalMinutes = AppServices.Config.AutoRefresh.IntervalMinutes.ToString();
    }

    [RelayCommand]
    public void SetRefreshIntervalPreset(string minutesText)
    {
        if (!int.TryParse(minutesText, out var minutes)) return;
        AutoRefreshEnabled = true;
        RefreshIntervalMinutes = Math.Clamp(minutes, 1, 1440).ToString();
    }

    [RelayCommand]
    public void SetRetentionPreset(string daysText)
    {
        if (!int.TryParse(daysText, out var days)) return;
        DataRetentionDays = Math.Clamp(days, 1, 365).ToString();
    }

    [RelayCommand]
    public async Task PruneExpiredDataAsync()
    {
        int days = int.TryParse(DataRetentionDays, out var parsed) ? Math.Clamp(parsed, 1, 365) : 30;
        DataRetentionDays = days.ToString();
        var (logs, traffic, quota) = await Task.Run(() =>
        {
            if (AppServices.Config is not null)
            {
                AppServices.Config.General.DataRetentionDays = days;
                AppServices.ConfigStore?.Save(AppServices.Config);
            }
            return AppServices.ApplyDataRetentionPolicy(logSummary: true);
        });
        Toast?.Invoke($"已按 {days} 天周期完成清理：日志 {logs} 个 · 流量记录 {traffic} 条 · 额度/时间线 {quota} 条");
    }

    partial void OnAutoSwitchEnabledChanged(bool value) => PersistAutoSwitchTogglesIfReady();
    partial void OnAutoSwitchAllowTakeoverProxyPoolChanged(bool value) => PersistAutoSwitchTogglesIfReady();

    private void PersistAutoSwitchTogglesIfReady()
    {
        if (_suppressAutoSwitchSave || AppServices.Config is null) return;
        AppServices.Config.AutoSwitch ??= new AutoSwitchConfig();
        AppServices.Config.AutoSwitch.Enabled = AutoSwitchEnabled;
        AppServices.Config.AutoSwitch.AllowTakeoverProxyPoolAccount = AutoSwitchAllowTakeoverProxyPool;
        if (int.TryParse(AutoSwitch5hThresholdPct, out var t5h))
            AppServices.Config.AutoSwitch.Gemini5hThresholdPct = t5h;
        if (int.TryParse(AutoSwitchWeeklyThresholdPct, out var twk))
            AppServices.Config.AutoSwitch.GeminiWeeklyThresholdPct = twk;
        if (int.TryParse(AutoSwitchMinTargetPct, out var tmin))
            AppServices.Config.AutoSwitch.MinTargetRemainingPct = tmin;
        if (int.TryParse(AutoSwitchCooldownMinutes, out var tcd))
            AppServices.Config.AutoSwitch.CooldownMinutes = tcd;
        AppServices.Config.AutoSwitch.EnsureNormalized();
        AppServices.SaveConfigInBackground();
    }

    public void ReloadFromConfig()
    {
        if (AppServices.Config is null) return;
        var c = AppServices.Config;
        Theme = string.Equals(c.Theme, "light", StringComparison.OrdinalIgnoreCase) ? "light" : "dark";
        AutoRefreshEnabled = c.AutoRefresh.Enabled;
        RefreshIntervalMinutes = c.AutoRefresh.IntervalMinutes.ToString();
        RefreshConcurrency = c.AutoRefresh.Concurrency.ToString();
        RefreshSlideDelayMs = c.AutoRefresh.SlideDelayMs.ToString();
        _suppressAutoSwitchSave = true;
        try
        {
            c.AutoSwitch ??= new AutoSwitchConfig();
            c.AutoSwitch.EnsureNormalized();
            AutoSwitchEnabled = c.AutoSwitch.Enabled;
            AutoSwitch5hThresholdPct = c.AutoSwitch.Gemini5hThresholdPct.ToString();
            AutoSwitchWeeklyThresholdPct = c.AutoSwitch.GeminiWeeklyThresholdPct.ToString();
            AutoSwitchMinTargetPct = c.AutoSwitch.MinTargetRemainingPct.ToString();
            AutoSwitchCooldownMinutes = c.AutoSwitch.CooldownMinutes.ToString();
            AutoSwitchAllowTakeoverProxyPool = c.AutoSwitch.AllowTakeoverProxyPoolAccount;
        }
        finally
        {
            _suppressAutoSwitchSave = false;
        }
        AutoStart = c.General.AutoStart;
        QuietStart = c.General.QuietStart;
        AutoStartProxy = c.General.AutoStartProxy;
        DataRetentionDays = c.General.EffectiveDataRetentionDays.ToString();
        AutoRestartOnHotSwitchFail = c.Switch.AutoRestartOnHotSwitchFail;
        SelfProxyMode = c.Proxy.EffectiveSelfProxyMode;
        SelfRouteSummaryText = AppServices.GetSelfProxyOptions().DescribeEffectiveRoute().SummaryText;
        IdeExecutable = c.Paths.IdeExecutable ?? "";
        CliExecutable = c.Paths.CliExecutable ?? "";
        ClassicExecutable = c.Paths.ClassicExecutable ?? "";
        DataDirectory = Core.Common.Utils.AppPaths.DataDirectory;
        DataStorageModeLabel = Core.Common.Utils.AppPaths.IsUsingPortableDataDirectory ? "程序根目录 data" : "AppData 目录";
        if (!string.IsNullOrWhiteSpace(Core.Common.Utils.AppPaths.LastMigratedFromDirectory))
            DataMigrationNotice = $"本次启动已自动从旧目录无损迁移 {Core.Common.Utils.AppPaths.LastMigratedFileCount} 个文件（旧目录保留作备份）";
        var legacyDir = Core.Common.Utils.AppPaths.FindBestLegacyDataDirectory();
        HasLegacyDataDirectory = !string.IsNullOrWhiteSpace(legacyDir);
        LegacyDataDirectoryHint = HasLegacyDataDirectory
            ? $"检测到旧版数据目录：{legacyDir}（自动迁移仅在 data 目录为空时执行；如需重新导入可点击右侧按钮，导入前自动备份当前文件）"
            : "";
        UserAgentOverride = c.UserAgent?.Override ?? "";
        BaselineUserAgent = HubFingerprint.Baseline();
        ToolUpdates.ReloadFromConfig();
        _ = ToolUpdates.EnsureLoadedAsync();

        var sync = c.AiToolSync ?? new AiToolSyncConfig();
        AiToolSyncEnabled = sync.Enabled;
        AiToolBaseUrl = string.IsNullOrWhiteSpace(sync.BaseUrl) ? AiToolSyncConfig.DefaultBaseUrl : sync.BaseUrl;
        AiToolSyncTokenInput = "";
        var plainTok = SyncTokenProtector.Unprotect(sync.ProtectedSyncToken);
        AiToolHasStoredToken = !string.IsNullOrWhiteSpace(plainTok);
        AiToolStoredTokenMask = AiToolHasStoredToken
            ? $"已加密保存（{SyncTokenProtector.Mask(plainTok)}），留空保持不变"
            : "尚未配置同步令牌（请在 AI-Tool「系统设置 → 安全」签发）";
        AiToolAutoUploadUsage = sync.AutoUploadCodexUsage;
        AiToolAutoReportRotation = sync.AutoReportCredentialRotation;
        AiToolAutoRestartDesktop = sync.AutoRestartCodexDesktopOnSwitch;
        AiToolExclusiveDesktopGoogle = sync.ExclusiveDesktopGoogleLease;
        AiToolAutoUploadGoogleUsage = sync.AutoUploadGoogleUsage;
        var st = AppServices.CodexSyncWorker?.GetStatus();
        DateTimeOffset? latestSyncAt = (st?.LastUsageSyncAt, st?.LastGoogleUsageSyncAt) switch
        {
            ({ } a, { } b) => a >= b ? a : b,
            ({ } a, null) => a,
            (null, { } b) => b,
            _ => null,
        };
        AiToolSyncStatusText = st is null
            ? "未初始化"
            : $"Codex 日志：待传 {st.PendingUsageCount} / 已传 {st.TotalUploadedCount} · Antigravity 日志：待传 {st.GooglePendingUsageCount} / 已传 {st.GoogleTotalUploadedCount}"
              + (latestSyncAt is { } at ? $" · 最近同步 {at.ToLocalTime():HH:mm:ss}" : "")
              + (!string.IsNullOrWhiteSpace(st.LastError) ? $" · 异常：{st.LastError}" : "");
    }

    [RelayCommand]
    public async Task TestAiToolSyncAsync()
    {
        if (IsTestingAiTool) return;
        string url = (AiToolBaseUrl ?? "").Trim();
        bool usingNewToken = !string.IsNullOrWhiteSpace(AiToolSyncTokenInput);
        string? token = usingNewToken
            ? AiToolSyncTokenInput.Trim()
            : SyncTokenProtector.Unprotect(AppServices.Config?.AiToolSync?.ProtectedSyncToken);
        if (string.IsNullOrWhiteSpace(token))
        {
            Toast?.Invoke("请先填写 AI-Tool 同步令牌（atsync_...）");
            return;
        }
        IsTestingAiTool = true;
        AiToolSyncStatusText = "正在验证 HTTPS + HMAC-SHA256 握手…";
        try
        {
            // 若用户在输入框粘贴了新令牌，测试时绝不携带旧令牌对应的 ClientId，避免服务端判定 client_id_mismatch
            string? expectedClientId = usingNewToken ? null : AppServices.Config?.AiToolSync?.ClientId;
            var ping = await AppServices.AiToolSyncClient.PingAsync(url, token, expectedClientId);
            if (!usingNewToken && AppServices.Config is not null)
            {
                AppServices.Config.AiToolSync ??= new AiToolSyncConfig();
                if (!string.Equals(AppServices.Config.AiToolSync.ClientId, ping.ClientId, StringComparison.OrdinalIgnoreCase))
                {
                    AppServices.Config.AiToolSync.ClientId = ping.ClientId;
                    AppServices.SaveConfigInBackground();
                }
            }
            var missingGoogleScopes = new[] { "google:read", "google:lease", "google:usage" }
                .Where(s => ping.Scopes is null || !ping.Scopes.Contains(s, StringComparer.OrdinalIgnoreCase))
                .ToArray();
            string scopeHint = missingGoogleScopes.Length > 0
                ? $"（提示：缺少 {string.Join(", ", missingGoogleScopes)}，可在 AI-Tool 点击「补齐权限」）"
                : "";
            AiToolSyncStatusText = $"✓ 连接成功 · 客户端「{ping.ClientName}」· 权限：{string.Join(", ", ping.Scopes ?? new List<string>())}{scopeHint}";
            Toast?.Invoke(usingNewToken
                ? $"AI-Tool 安全同步校验成功（{ping.ClientName}），请点右上角「保存设置」固化新令牌"
                : $"AI-Tool 安全同步校验成功（{ping.ClientName}）{scopeHint}");
        }
        catch (Exception ex)
        {
            AiToolSyncStatusText = $"✗ 校验失败：{ex.Message}";
            Toast?.Invoke($"AI-Tool 同步校验失败：{ex.Message}");
        }
        finally
        {
            IsTestingAiTool = false;
        }
    }

    [RelayCommand]
    public void ClearAiToolSyncToken()
    {
        AiToolSyncTokenInput = "";
        if (AppServices.Config is not null)
        {
            AppServices.Config.AiToolSync ??= new AiToolSyncConfig();
            AppServices.Config.AiToolSync.ProtectedSyncToken = null;
            AppServices.Config.AiToolSync.ClientId = null;
            AppServices.Config.AiToolSync.Enabled = false;
            AiToolSyncEnabled = false;
            AppServices.SaveConfigInBackground();
        }
        AiToolHasStoredToken = false;
        AiToolStoredTokenMask = "尚未配置同步令牌（请在 AI-Tool「系统设置 → 安全」签发）";
        Toast?.Invoke("已清除本地保存的 AI-Tool 同步令牌");
    }

    [RelayCommand]
    public async Task SyncCodexUsageNowAsync()
    {
        if (AppServices.CodexSyncWorker is null) return;
        var (uploaded, pending, err) = await AppServices.CodexSyncWorker.RunSyncOnceAsync(forceRefreshSources: true);
        ReloadFromConfig();
        Toast?.Invoke(string.IsNullOrWhiteSpace(err)
            ? $"同步完成：本次上传 {uploaded} 条调用日志，待传 {pending} 条"
            : $"同步异常：{err}（待传 {pending} 条）");
    }

    [RelayCommand]
    public void SetSelfProxyMode(string mode)
    {
        if (AppServices.Config is null) return;
        var normalized = SelfProxyModes.Normalize(mode);
        SelfProxyMode = normalized;
        AppServices.SetSelfProxyMode(normalized);
        SelfRouteSummaryText = AppServices.GetSelfProxyOptions().DescribeEffectiveRoute().SummaryText;
        Toast?.Invoke(normalized switch
        {
            SelfProxyModes.Upstream => "本程序自身已切为「上游代理」",
            SelfProxyModes.Direct => "本程序自身已切为「强制直连」",
            _ => "本程序自身已切为「跟随系统代理」",
        });
    }

    [RelayCommand]
    public void SetTheme(string t)
    {
        var normalized = string.Equals(t, "light", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
        Theme = normalized.ToLowerInvariant();
        ThemeChanged?.Invoke(normalized);
    }

    [RelayCommand]
    public void BrowseIde()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "可执行文件 (*.exe)|*.exe",
            Title = "选择 Antigravity IDE 主程序",
        };
        if (dlg.ShowDialog() == true) IdeExecutable = dlg.FileName;
    }

    [RelayCommand]
    public void BrowseCli()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "可执行文件 (*.exe)|*.exe",
            Title = "选择 agy CLI 程序",
        };
        if (dlg.ShowDialog() == true) CliExecutable = dlg.FileName;
    }

    [RelayCommand]
    public void BrowseClassic()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "可执行文件 (*.exe)|*.exe",
            Title = "选择经典款 Antigravity 主程序",
        };
        if (dlg.ShowDialog() == true) ClassicExecutable = dlg.FileName;
    }

    [RelayCommand]
    public void OpenDataFolder()
    {
        OpenDirectory(DataDirectory);
    }

    [RelayCommand]
    public void OpenLogsFolder()
    {
        OpenDirectory(Core.Common.Utils.AppPaths.LogsDirectory);
    }

    [RelayCommand]
    public async Task MigrateLegacyDataAsync()
    {
        var legacyDir = Core.Common.Utils.AppPaths.FindBestLegacyDataDirectory();
        if (string.IsNullOrWhiteSpace(legacyDir))
        {
            Toast?.Invoke("未检测到可迁移的旧版数据目录");
            return;
        }

        string targetDir = Core.Common.Utils.AppPaths.DataDirectory;
        var confirm = System.Windows.MessageBox.Show(
            $"确定将旧版数据重新导入到当前数据目录吗？\n\n源目录（不会删除）：\n{legacyDir}\n\n目标目录：\n{targetDir}\n\n说明：目标目录中已有的同名文件在覆盖前会自动备份为 .pre-migrate.bak；导入完成后请重启软件生效。",
            "从旧目录迁移数据",
            System.Windows.MessageBoxButton.OKCancel,
            System.Windows.MessageBoxImage.Information);
        if (confirm != System.Windows.MessageBoxResult.OK) return;

        var (ok, copied, msg) = await Task.Run(() =>
            Core.Common.Utils.AppPaths.ForceMigrateFromLegacyDirectory(legacyDir, targetDir));
        if (ok)
            DataMigrationNotice = $"已手动迁移 {copied} 个文件，请重启 AIToolManager 使全部模块加载迁移后的数据";
        Toast?.Invoke(msg);
    }

    [RelayCommand]
    public async Task ExportAccountsAsync()
    {
        if (AppServices.AccountStore is null) return;
        var all = await Task.Run(() => AppServices.AccountStore.ListAll());
        if (all.Count == 0)
        {
            Toast?.Invoke("当前暂无可导出的账号");
            return;
        }
        var warn = System.Windows.MessageBox.Show(
            $"即将导出 {all.Count} 个账号的备份 JSON。\n\n⚠ 安全提醒：导出文件包含明文 refresh_token，请妥善保管并切勿上传或泄露给他人。",
            "导出账号备份", System.Windows.MessageBoxButton.OKCancel, System.Windows.MessageBoxImage.Warning);
        if (warn != System.Windows.MessageBoxResult.OK) return;

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "JSON 备份文件 (*.json)|*.json",
            FileName = $"antigravity-accounts-{DateTime.Now:yyyyMMdd-HHmm}.json",
            Title = "保存账号备份 JSON",
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            string targetFile = dlg.FileName;
            await Task.Run(() =>
            {
                var json = AppServices.AccountStore.ExportBackupJson();
                System.IO.File.WriteAllText(targetFile, json, System.Text.Encoding.UTF8);
            });
            Toast?.Invoke($"已导出 {all.Count} 个账号到 {System.IO.Path.GetFileName(targetFile)}");
        }
        catch (Exception ex)
        {
            Toast?.Invoke($"导出失败：{ex.Message}");
        }
    }

    private void OpenDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        _ = Task.Run(() =>
        {
            try
            {
                System.IO.Directory.CreateDirectory(path);
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = path,
                    UseShellExecute = true,
                });
            }
            catch (Exception ex) { Toast?.Invoke(ex.Message); }
        });
    }

    [RelayCommand]
    public async Task SaveAsync()
    {
        // 1. 先做全量校验，失败时绝不污染内存配置和系统计划任务
        var ua = string.IsNullOrWhiteSpace(UserAgentOverride) ? null : UserAgentOverride.Trim();
        if (ua is not null && !HubFingerprint.IsValidPair(ua))
        {
            Toast?.Invoke("UA 覆写非法：必须包含 antigravity/hub 签名与 cl= 数字（版本与 CL 成对同源）");
            return;
        }
        int interval = int.TryParse(RefreshIntervalMinutes, out var mi) ? Math.Clamp(mi, 1, 1440) : 30;
        int concurrency = int.TryParse(RefreshConcurrency, out var mc) ? Math.Clamp(mc, 1, 10) : 5;
        int slideDelayMs = int.TryParse(RefreshSlideDelayMs, out var md) ? Math.Clamp(md, 0, 5000) : 200;
        int retentionDays = int.TryParse(DataRetentionDays, out var mr) ? Math.Clamp(mr, 1, 365) : 30;

        string nextAiToolUrl = string.IsNullOrWhiteSpace(AiToolBaseUrl) ? AiToolSyncConfig.DefaultBaseUrl : AiToolBaseUrl.Trim().TrimEnd('/');
        if (AiToolSyncEnabled || !string.IsNullOrWhiteSpace(AiToolBaseUrl))
        {
            try { AiToolSyncClient.ValidateBaseUrl(nextAiToolUrl); }
            catch (Exception ex)
            {
                Toast?.Invoke(ex.Message);
                return;
            }
        }
        string? newRawAiToolToken = string.IsNullOrWhiteSpace(AiToolSyncTokenInput) ? null : AiToolSyncTokenInput.Trim();
        if (newRawAiToolToken is not null)
        {
            int dot = newRawAiToolToken.IndexOf('.');
            if (!newRawAiToolToken.StartsWith("atsync_", StringComparison.Ordinal)
                || dot <= "atsync_".Length
                || dot >= newRawAiToolToken.Length - 1)
            {
                Toast?.Invoke("AI-Tool 同步令牌格式无效（必须为 atsync_<keyId>.<secret>）");
                return;
            }
        }

        RefreshIntervalMinutes = interval.ToString();
        RefreshConcurrency = concurrency.ToString();
        RefreshSlideDelayMs = slideDelayMs.ToString();
        DataRetentionDays = retentionDays.ToString();

        int autoSw5h = int.TryParse(AutoSwitch5hThresholdPct, out var as5) ? Math.Clamp(as5, 1, 95) : 15;
        int autoSwWk = int.TryParse(AutoSwitchWeeklyThresholdPct, out var asw) ? Math.Clamp(asw, 0, 95) : 10;
        int autoSwMin = int.TryParse(AutoSwitchMinTargetPct, out var asm) ? Math.Clamp(asm, 5, 100) : 30;
        int autoSwCool = int.TryParse(AutoSwitchCooldownMinutes, out var asc) ? Math.Clamp(asc, 1, 1440) : 10;
        AutoSwitch5hThresholdPct = autoSw5h.ToString();
        AutoSwitchWeeklyThresholdPct = autoSwWk.ToString();
        AutoSwitchMinTargetPct = autoSwMin.ToString();
        AutoSwitchCooldownMinutes = autoSwCool.ToString();

        // 2. 应用开机自启计划任务（schtasks.exe 可能耗时数秒，必须放在后台线程，绝不阻塞 UI）
        var c = AppServices.Config;
        bool desiredAutoStart = AutoStart;
        bool autoStartChanged = c.General.AutoStart != desiredAutoStart;
        string? autoStartWarning = null;
        if (autoStartChanged)
        {
            var (ok, err) = await Task.Run(() =>
            {
                bool success = Services.AutoStartService.SetEnabled(desiredAutoStart, out var errMsg);
                return (success, errMsg);
            });
            if (!ok)
            {
                autoStartWarning = err;
                AutoStart = c.General.AutoStart; // 回滚 UI 勾选
            }
            else
            {
                c.General.AutoStart = desiredAutoStart;
            }
        }

        // 3. 写入配置并在后台原子落盘（触发 ConfigSaved 事件热重建定时器与代理客户端）
        c.AutoRefresh.Enabled = AutoRefreshEnabled;
        c.AutoRefresh.IntervalMinutes = interval;
        c.AutoRefresh.Concurrency = concurrency;
        c.AutoRefresh.SlideDelayMs = slideDelayMs;
        c.AutoSwitch ??= new AutoSwitchConfig();
        c.AutoSwitch.Enabled = AutoSwitchEnabled;
        c.AutoSwitch.Gemini5hThresholdPct = autoSw5h;
        c.AutoSwitch.GeminiWeeklyThresholdPct = autoSwWk;
        c.AutoSwitch.MinTargetRemainingPct = autoSwMin;
        c.AutoSwitch.CooldownMinutes = autoSwCool;
        c.AutoSwitch.AllowTakeoverProxyPoolAccount = AutoSwitchAllowTakeoverProxyPool;
        c.General.QuietStart = QuietStart;
        c.General.AutoStartProxy = AutoStartProxy;
        c.General.DataRetentionDays = retentionDays;
        c.Switch.AutoRestartOnHotSwitchFail = AutoRestartOnHotSwitchFail;
        c.Proxy.SetSelfProxyMode(SelfProxyMode);
        c.Paths.IdeExecutable = string.IsNullOrWhiteSpace(IdeExecutable) ? null : IdeExecutable.Trim();
        c.Paths.CliExecutable = string.IsNullOrWhiteSpace(CliExecutable) ? null : CliExecutable.Trim();
        c.Paths.ClassicExecutable = string.IsNullOrWhiteSpace(ClassicExecutable) ? null : ClassicExecutable.Trim();
        c.UserAgent ??= new UserAgentConfig();
        c.UserAgent.Override = ua;
        c.UserAgent.Saved = ua;

        c.AiToolSync ??= new AiToolSyncConfig();
        c.AiToolSync.Enabled = AiToolSyncEnabled;
        c.AiToolSync.BaseUrl = nextAiToolUrl;
        if (newRawAiToolToken is not null)
        {
            c.AiToolSync.ProtectedSyncToken = SyncTokenProtector.Protect(newRawAiToolToken);
            c.AiToolSync.ClientId = null;
            AiToolSyncTokenInput = "";
            AiToolHasStoredToken = true;
            AiToolStoredTokenMask = $"已加密保存（{SyncTokenProtector.Mask(newRawAiToolToken)}），留空保持不变";
        }
        c.AiToolSync.AutoUploadCodexUsage = AiToolAutoUploadUsage;
        c.AiToolSync.AutoReportCredentialRotation = AiToolAutoReportRotation;
        c.AiToolSync.AutoRestartCodexDesktopOnSwitch = AiToolAutoRestartDesktop;
        c.AiToolSync.ExclusiveDesktopGoogleLease = AiToolExclusiveDesktopGoogle;
        c.AiToolSync.AutoUploadGoogleUsage = AiToolAutoUploadGoogleUsage;

        AppServices.SaveConfigInBackground();
        Toast?.Invoke(autoStartWarning is null
            ? "设置已保存并立即生效"
            : $"设置已保存（开机自启未生效：{autoStartWarning}）");
    }
}
