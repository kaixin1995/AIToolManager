using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using AIToolManager.App;
using AIToolManager.App.ViewModels;
using AIToolManager.App.Views;
using Core.Accounts.AiToolSync;
using Core.Common.Config;
using Core.Common.Tools;
using Xunit;
using ZstdSharp;
using MainWindow = AIToolManager.App.MainWindow;

namespace AIToolManager.Tests;

/// <summary>
/// 主程序层的 AI-Tool 安全联动 + Codex 切号端到端验证与 WPF 多 DPI 渲染排版测试：
/// 全部在 AppTestHost 隔离目录 + 本地回环 Mock AI-Tool 服务器中运行，绝不触碰真实 ~/.codex 或真实配置。
/// </summary>
public class AiToolSyncAppTests
{
    private const double PixelTolerance = 0.5;
    private static AppTestHost Host => AppTestHost.Shared;

    [Fact]
    public async Task Settings_ai_tool_sync_validates_before_mutating_persists_with_dpapi_and_handshakes_safely()
    {
        _ = Host;
        const string validToken = "atsync_appkey01.supersecretvalue123";
        const string rotatedToken = "atsync_appkey02.anothersecretvalue456";

        var seenClientIdHeaders = new List<string?>();
        using var server = StartMockAiToolServer(
            expectedTokens: new Dictionary<string, (string ClientId, string ClientName)>
            {
                [validToken] = ("client-alpha", "Win Desktop Alpha"),
                [rotatedToken] = ("client-beta", "Win Desktop Beta"),
            },
            onRequest: (path, clientIdHeader, _) =>
            {
                if (path == "/sync/v1/ping")
                    seenClientIdHeaders.Add(clientIdHeader);
            });

        // 验证隐私红线：默认配置绝不能预置任何私人域名
        Assert.Equal("", AiToolSyncConfig.DefaultBaseUrl);
        Assert.Equal("", new AiToolSyncConfig().BaseUrl);

        var origSync = SnapshotSyncConfig(AppServices.Config.AiToolSync);
        int origInterval = AppServices.Config.AutoRefresh.IntervalMinutes;
        try
        {
            var vm = AppTestHost.RunOnUi(() => new SettingsViewModel());
            var toasts = new List<string>();
            vm.Toast += m => toasts.Add(m);

            AppTestHost.RunOnUi(vm.ReloadFromConfig);

            // 1. 公网 HTTP 地址在保存前必须被拦截，且不能污染内存中的其他设置（如 RefreshIntervalMinutes）
            AppTestHost.RunOnUi(() =>
            {
                vm.RefreshIntervalMinutes = "17";
                vm.AiToolSyncEnabled = true;
                vm.AiToolBaseUrl = "http://aitool.example.com:5029";
                vm.AiToolSyncTokenInput = validToken;
            });
            await vm.SaveAsync();
            Assert.Contains(toasts, t => t.Contains("HTTPS"));
            Assert.Equal(origInterval, AppServices.Config.AutoRefresh.IntervalMinutes);
            Assert.False(AppServices.Config.AiToolSync.Enabled);

            // 2. 畸形令牌（缺少点号）也必须在写入前被拦截，不能污染 AiToolSync.Enabled
            toasts.Clear();
            AppTestHost.RunOnUi(() =>
            {
                vm.AiToolBaseUrl = server.BaseUrl;
                vm.AiToolSyncTokenInput = "atsync_nodot";
            });
            await vm.SaveAsync();
            Assert.Contains(toasts, t => t.Contains("格式无效"));
            Assert.False(AppServices.Config.AiToolSync.Enabled);

            // 3. 合法地址 + 合法令牌保存：DPAPI 加密落盘，config.json 中无明文令牌，输入框自动清空
            toasts.Clear();
            AppTestHost.RunOnUi(() =>
            {
                vm.RefreshIntervalMinutes = origInterval.ToString();
                vm.AiToolSyncEnabled = true;
                vm.AiToolBaseUrl = server.BaseUrl;
                vm.AiToolSyncTokenInput = validToken;
            });
            await vm.SaveAsync();
            AppServices.FlushPendingConfigSaves();

            Assert.True(AppServices.Config.AiToolSync.Enabled);
            Assert.Equal(server.BaseUrl, AppServices.Config.AiToolSync.BaseUrl);
            Assert.Equal("", vm.AiToolSyncTokenInput);
            Assert.True(vm.AiToolHasStoredToken);
            Assert.Contains("atsync_app", vm.AiToolStoredTokenMask);
            Assert.Equal(validToken, SyncTokenProtector.Unprotect(AppServices.Config.AiToolSync.ProtectedSyncToken));

            string persistedJson = File.ReadAllText(Path.Combine(Host.Root, "config.json"));
            Assert.DoesNotContain("supersecretvalue123", persistedJson);

            // 4. 测试已存令牌握手：成功后自动记录服务端返回的 clientId
            await vm.TestAiToolSyncAsync();
            Assert.Contains("连接成功", vm.AiToolSyncStatusText);
            Assert.Contains("Win Desktop Alpha", vm.AiToolSyncStatusText);
            Assert.Equal("client-alpha", AppServices.Config.AiToolSync.ClientId);

            // 5. 输入框粘贴新令牌测试握手：绝不能携带旧的 client-alpha 头，且不篡改未保存的旧 ClientId
            seenClientIdHeaders.Clear();
            AppTestHost.RunOnUi(() => vm.AiToolSyncTokenInput = rotatedToken);
            await vm.TestAiToolSyncAsync();
            Assert.Single(seenClientIdHeaders);
            Assert.Null(seenClientIdHeaders[0]);
            Assert.Contains("Win Desktop Beta", vm.AiToolSyncStatusText);
            Assert.Equal("client-alpha", AppServices.Config.AiToolSync.ClientId);

            // 6. 清除令牌命令：清空密文、ClientId 并关闭联动
            AppTestHost.RunOnUi(vm.ClearAiToolSyncToken);
            Assert.False(vm.AiToolSyncEnabled);
            Assert.False(vm.AiToolHasStoredToken);
            Assert.Null(AppServices.Config.AiToolSync.ProtectedSyncToken);
            Assert.Null(AppServices.Config.AiToolSync.ClientId);

            // 7. 无 AI-Tool 独立模式保障：AI-Tool 仅为可选增强，关闭且地址留空时可正常保存设置、后台同步静默跳过、默认本地账号页完全独立运行
            toasts.Clear();
            AppTestHost.RunOnUi(() =>
            {
                vm.AiToolSyncEnabled = false;
                vm.AiToolBaseUrl = "";
                vm.AiToolSyncTokenInput = "";
            });
            await vm.SaveAsync();
            Assert.Contains(toasts, t => t.Contains("已保存"));
            Assert.False(AppServices.Config.AiToolSync.Enabled);
            Assert.Equal("", AppServices.Config.AiToolSync.BaseUrl);
            var noopSync = await AppServices.CodexSyncWorker.RunSyncOnceAsync();
            Assert.Null(noopSync.Error);
            var standaloneAccountsVm = AppTestHost.RunOnUi(() => new AccountsViewModel());
            try
            {
                Assert.False(standaloneAccountsVm.IsAiToolSyncEnabled);
                Assert.True(standaloneAccountsVm.IsLocalStandaloneMode);
                Assert.True(standaloneAccountsVm.IsAntigravityTab);
                Assert.False(standaloneAccountsVm.IsGoogleAiToolTab);
                Assert.False(standaloneAccountsVm.IsCodexTab);

                // 未开启 AI-Tool 时，尝试切换云端 Tab 必须保持在纯本地独立模式
                await standaloneAccountsVm.SwitchProviderTabCommand.ExecuteAsync("google-aitool");
                Assert.True(standaloneAccountsVm.IsAntigravityTab);
                Assert.False(standaloneAccountsVm.IsGoogleAiToolTab);
            }
            finally
            {
                standaloneAccountsVm.Dispose();
            }
        }
        finally
        {
            AppServices.Config.AiToolSync = origSync;
            AppServices.Config.AutoRefresh.IntervalMinutes = origInterval;
            AppServices.SaveConfig();
        }
    }

    [Fact]
    public async Task Accounts_codex_tab_end_to_end_pull_switch_refresh_quota_and_sync_usage()
    {
        _ = Host;
        const string token = "atsync_e2ekey01.e2esecret987654";

        // 确认 AppTestHost 已将 CodexSwitcher 完全隔离在临时目录，未指向真实用户目录
        Assert.StartsWith(Host.Root, AppServices.CodexSwitcher.CodexHome, StringComparison.OrdinalIgnoreCase);

        // 先在隔离的 .codex 目录写入带 custom provider 的 config.toml，验证切号时自动清理
        Directory.CreateDirectory(AppServices.CodexSwitcher.CodexHome);
        File.WriteAllText(AppServices.CodexSwitcher.ConfigTomlPath, """
            model = "gpt-6.1-terra"
            model_provider = "custom"
            [model_providers.custom]
            base_url = "http://192.168.1.10:5029/v1"
            [mcp_servers.keepme]
            url = "http://127.0.0.1:9999/mcp"
            """);

        int quotaRefreshCalls = 0;
        var googleQuotaRefreshIds = new List<string>();
        var codexQuotaRefreshIds = new List<string>();
        var uploadedUsageKeys = new List<string>();
        using var server = StartMockAiToolServer(
            expectedTokens: new Dictionary<string, (string, string)> { [token] = ("cli-e2e", "E2E Host") },
            onQuotaRefresh: () => quotaRefreshCalls++,
            onCodexQuotaRefresh: id => codexQuotaRefreshIds.Add(id),
            onGoogleQuotaRefresh: id => googleQuotaRefreshIds.Add(id),
            onUsageUpload: keys => uploadedUsageKeys.AddRange(keys));

        // 验证隐私红线：默认配置绝不能预置任何私人域名
        Assert.Equal("", AiToolSyncConfig.DefaultBaseUrl);
        Assert.Equal("", new AiToolSyncConfig().BaseUrl);

        var origSync = SnapshotSyncConfig(AppServices.Config.AiToolSync);
        bool origAutoRefreshEnabled = AppServices.Config.AutoRefresh.Enabled;
        int origAutoRefreshInterval = AppServices.Config.AutoRefresh.IntervalMinutes;
        try
        {
            AppServices.Config.AiToolSync = new AiToolSyncConfig
            {
                Enabled = true,
                BaseUrl = server.BaseUrl,
                ClientId = "cli-e2e",
                ProtectedSyncToken = SyncTokenProtector.Protect(token),
                AutoUploadCodexUsage = true,
                AutoReportCredentialRotation = true,
                AutoRestartCodexDesktopOnSwitch = false, // 测试绝不重启本机可能运行的 ChatGPT.exe
            };

            var accountsVm = AppTestHost.RunOnUi(() => new AccountsViewModel());
            try
            {
            var toasts = new List<string>();
            accountsVm.Toast += m => toasts.Add(m);

            // 开启 AI-Tool 后与本地账号页互斥：默认自动进入 Antigravity (AI-Tool)，且不允许回切本地 Tab
            Assert.True(accountsVm.IsAiToolSyncEnabled);
            Assert.True(accountsVm.IsGoogleAiToolTab);
            Assert.False(accountsVm.IsAntigravityTab);
            await accountsVm.SwitchProviderTabCommand.ExecuteAsync("antigravity");
            Assert.True(accountsVm.IsGoogleAiToolTab);
            Assert.False(accountsVm.IsAntigravityTab);

            // 切换到 Codex Tab -> 自动触发首次拉取
            await accountsVm.SwitchProviderTabCommand.ExecuteAsync("codex");
            Assert.True(accountsVm.IsCodexTab);
            Assert.False(accountsVm.IsAntigravityTab);
            Assert.True(accountsVm.Codex.IsConnected);
            Assert.DoesNotContain(server.BaseUrl, accountsVm.Codex.StatusBannerText); // 状态横幅绝不暴露服务端 URL
            Assert.Equal(4, accountsVm.Codex.TotalCount);
            Assert.Equal(1, accountsVm.Codex.HealthyCount);
            Assert.False(accountsVm.Codex.IsOfficialConfigClean);

            // 验证 4 种账号状态的门禁与余量换算（已用 -> 剩余）
            var healthy = accountsVm.Codex.Accounts.Single(a => a.Id == "codex-ok");
            var cooling = accountsVm.Codex.Accounts.Single(a => a.Id == "codex-cool");
            var reauth = accountsVm.Codex.Accounts.Single(a => a.Id == "codex-reauth");
            var disabled = accountsVm.Codex.Accounts.Single(a => a.Id == "codex-disabled");

            Assert.True(healthy.CanSwitch);
            Assert.Equal(77, healthy.FiveHourRemainingPct); // 100 - 23.4 = 76.6 -> 77
            Assert.Equal(60, healthy.WeeklyRemainingPct);   // 100 - 40.0 = 60
            Assert.False(cooling.CanSwitch);
            Assert.Equal("warning", cooling.StatusKind);
            Assert.False(reauth.CanSwitch);
            Assert.Equal("error", reauth.StatusKind);
            // 代理侧停用的账号允许切号供本机 Codex 桌面端独占使用（与 AI-Tool 服务端策略一致）
            Assert.True(disabled.CanSwitch);
            Assert.Equal("代理已停", disabled.Status);
            Assert.Equal("muted", disabled.StatusKind);

            // 搜索过滤与无匹配空态
            AppTestHost.RunOnUi(() => accountsVm.Codex.SearchText = "nobody-matches-xyz");
            Assert.True(accountsVm.Codex.ShowNoFilterMatch);
            Assert.False(accountsVm.Codex.HasFilteredResults);
            AppTestHost.RunOnUi(() => accountsVm.Codex.SearchText = "alpha");
            Assert.Single(accountsVm.Codex.FilteredAccounts);
            AppTestHost.RunOnUi(() => accountsVm.Codex.SearchText = "");

            // 切号：向模拟服务端申请租约 -> 自动清理 config.toml -> 原子写入隔离目录 auth.json（且绝不触发真实 Codex Desktop 重启）
            await accountsVm.Codex.SwitchCodexAccountAsync(healthy);
            Assert.True(accountsVm.Codex.IsOfficialConfigClean);
            Assert.DoesNotContain("已重启 Codex Desktop", accountsVm.Codex.StatusBannerText);
            var auth = AppServices.CodexSwitcher.ReadCurrentAuth();
            Assert.NotNull(auth?.Tokens);
            Assert.Equal("at-e2e-ok", auth!.Tokens!.AccessToken);
            Assert.Equal("ws-alpha-001", auth.Tokens.AccountId);
            Assert.True(accountsVm.Codex.Accounts.Single(a => a.Id == "codex-ok").IsCurrentAccount);
            Assert.Contains("[mcp_servers.keepme]", File.ReadAllText(AppServices.CodexSwitcher.ConfigTomlPath));

            // 刷新远端额度
            await accountsVm.Codex.RefreshRemoteQuotaAsync(accountsVm.Codex.Accounts.Single(a => a.Id == "codex-ok"));
            Assert.Equal(1, quotaRefreshCalls);

            // 写入一份隔离的官方 .jsonl.zst 并点击「立即回传日志」
            string sessDir = Path.Combine(AppServices.CodexSwitcher.CodexHome, "sessions", "2026", "12", "29");
            Directory.CreateDirectory(sessDir);
            string nowIso = DateTimeOffset.UtcNow.ToString("O");
            string rolloutText = string.Join('\n', new[]
            {
                JsonSerializer.Serialize(new
                {
                    timestamp = nowIso,
                    ordinal = 0,
                    type = "session_meta",
                    payload = new { session_id = "sess-e2e", model_provider = "openai", account_id = "ws-alpha-001" },
                }),
                JsonSerializer.Serialize(new
                {
                    timestamp = nowIso,
                    ordinal = 1,
                    type = "turn_context",
                    payload = new { turn_id = "turn-e2e", model = "gpt-5.4", effort = "high" },
                }),
                JsonSerializer.Serialize(new
                {
                    timestamp = nowIso,
                    ordinal = 2,
                    type = "token_usage_record",
                    payload = new
                    {
                        thread_id = "sess-e2e",
                        turn_id = "turn-e2e",
                        response_id = "resp_e2e_001",
                        usage = new { input_tokens = 5000, cached_input_tokens = 3000, output_tokens = 200, total_tokens = 5200 },
                    },
                }),
            });
            using (var comp = new Compressor())
            {
                File.WriteAllBytes(
                    Path.Combine(sessDir, "rollout-e2e.jsonl.zst"),
                    comp.Wrap(Encoding.UTF8.GetBytes(rolloutText)).ToArray());
            }

            // 验证后台守护器推送 StatusChanged 时，Codex 与 Antigravity(AI-Tool) 的日志回传摘要实时刷新（无需手动点按钮）
            var workerRun = await AppServices.CodexSyncWorker.RunSyncOnceAsync(forceRefreshSources: true);
            Assert.Null(workerRun.Error);
            Assert.Contains("resp:resp_e2e_001", uploadedUsageKeys);
            AppTestHost.RunOnUi(() => { }); // 冲刷 Dispatcher 队列中的 BeginInvoke 状态回调
            Assert.Contains("待传 0 条", accountsVm.Codex.UsageSyncSummaryText);
            Assert.Contains("累计 1 条", accountsVm.Codex.UsageSyncSummaryText);
            Assert.Contains("待传 0 条", accountsVm.GoogleCloud.UsageSyncSummaryText);

            // 验证开启 AI-Tool 后自动刷额支持 2/3 分钟档位，且后台自动刷额仅通过 AI-Tool 服务端刷新（不直连 Google/OpenAI）
            googleQuotaRefreshIds.Clear();
            codexQuotaRefreshIds.Clear();
            var (refreshedCloud, failedCloud) = await accountsVm.RefreshAiToolQuotasSilentlyAsync(forceAll: true);
            Assert.Equal(0, failedCloud);
            // 仅刷新健康/可刷账号：Google 1 个（跳过上游封禁账号），Codex 3 个（跳过 requiresReauth 账号）
            Assert.Equal(new[] { "google-ok" }, googleQuotaRefreshIds);
            Assert.Contains("codex-ok", codexQuotaRefreshIds);
            Assert.Contains("codex-cool", codexQuotaRefreshIds);
            Assert.Contains("codex-disabled", codexQuotaRefreshIds);
            Assert.DoesNotContain("codex-reauth", codexQuotaRefreshIds);
            Assert.Equal(4, refreshedCloud);
            Assert.Contains("自动刷额于", accountsVm.GoogleCloud.StatusBannerText);
            Assert.Contains("自动刷额于", accountsVm.Codex.StatusBannerText);

            AppTestHost.RunOnUi(() => accountsVm.SetAutoRefreshInterval("2"));
            Assert.Equal("2", accountsVm.AutoRefreshPresetKey);
            Assert.True(AppServices.Config.AutoRefresh.Enabled);
            Assert.Equal(2, AppServices.Config.AutoRefresh.IntervalMinutes);

            // 验证开启 AI-Tool 后仪表盘同样支持 2/3 分钟刷额档位，但绝不走本地直刷或本地直切，防止本机 IP 与 AI-Tool 代理池撞车
            var dashVm = AppTestHost.RunOnUi(() => new DashboardViewModel());
            try
            {
                bool localRefreshCalled = false;
                bool cloudRefreshCalled = false;
                string? navigatedPage = null;
                dashVm.RemoteQuotaRefreshRequested += () => { localRefreshCalled = true; return Task.FromResult((0, 0)); };
                dashVm.CloudAccountsRefreshRequested += () => { cloudRefreshCalled = true; return Task.CompletedTask; };
                dashVm.NavigateRequested += p => navigatedPage = p;
                AppTestHost.RunOnUi(dashVm.SyncAutoRefreshPresetFromConfig);
                Assert.True(dashVm.IsAiToolSyncEnabled);
                Assert.False(dashVm.IsLocalStandaloneMode);
                Assert.Equal("2", dashVm.AutoRefreshPresetKey);
                AppTestHost.RunOnUi(() => dashVm.SetAutoRefreshInterval("3"));
                Assert.Equal("3", dashVm.AutoRefreshPresetKey);
                Assert.Equal(3, AppServices.Config.AutoRefresh.IntervalMinutes);
                await dashVm.RefreshAllQuotasAsync();
                Assert.False(localRefreshCalled);
                Assert.True(cloudRefreshCalled);
                await dashVm.SwitchToBestAsync();
                Assert.Equal("accounts", navigatedPage);
            }
            finally
            {
                dashVm.Dispose();
            }

            // 关闭 AI-Tool 联动后立刻恢复纯本地独立模式
            AppServices.Config.AiToolSync.Enabled = false;
            AppTestHost.RunOnUi(() => accountsVm.SyncAiToolModeFromConfig(autoLoadIfEmpty: false));
            Assert.False(accountsVm.IsAiToolSyncEnabled);
            Assert.True(accountsVm.IsAntigravityTab);
            Assert.False(accountsVm.IsGoogleAiToolTab);
            Assert.False(accountsVm.IsCodexTab);
            }
            finally
            {
                accountsVm.Dispose();
            }
        }
        finally
        {
            AppServices.Config.AiToolSync = origSync;
            AppServices.Config.AutoRefresh.Enabled = origAutoRefreshEnabled;
            AppServices.Config.AutoRefresh.IntervalMinutes = origAutoRefreshInterval;
            AppServices.SaveConfig();
        }
    }

    [Fact]
    public void Codex_and_settings_views_render_cleanly_across_dpis_without_clipping_or_binding_errors()
    {
        _ = Host;

        var (problems, bindingErrors) = AppTestHost.RunOnUi(() =>
        {
            var bindingCapture = new BindingTraceListener();
            PresentationTraceSources.Refresh();
            PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;
            PresentationTraceSources.DataBindingSource.Listeners.Add(bindingCapture);

            var window = new MainWindow();
            typeof(MainWindow).GetField("_runtimeInitialized", AppTestHost.Private)!.SetValue(window, true);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000;
            window.Top = -20000;
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.Show();

            var layoutProblems = new List<string>();
            try
            {
                var main = (MainViewModel)window.DataContext;

                // 准备长文本边界数据给 Settings 页的 AI-Tool 卡片
                main.Settings.ReloadFromConfig();
                main.Settings.AiToolSyncEnabled = true;
                main.Settings.AiToolBaseUrl = "https://aitool.example.com:5029";
                main.Settings.AiToolStoredTokenMask = "已加密保存（atsync_aabb…90），留空保持不变";
                main.Settings.AiToolSyncStatusText = "✓ 连接成功 · 客户端「Desktop-Workstation-Win11」· 权限：codex:read, codex:lease, codex:report, codex:usage";
                main.Settings.DataStorageModeLabel = "程序根目录 data";
                main.Settings.DataMigrationNotice = "本次启动已自动从旧目录无损迁移 18 个文件（旧目录保留作备份）";
                main.Settings.HasLegacyDataDirectory = true;
                main.Settings.LegacyDataDirectoryHint = "检测到旧版数据目录：C:\\Users\\demo\\AppData\\Roaming\\AIToolManager（自动迁移仅在 data 目录为空时执行；如需重新导入可点击右侧按钮，导入前自动备份当前文件）";

                // 准备包含真实长中文倒计时文案的多态 Codex 账号卡片（复现并严防挤字截断）
                var sampleCodexRows = new List<CodexAccountRowVm>
                {
                    new(new SyncCodexAccountDto
                    {
                        Id = "c1", DisplayName = "Team-Primary", Email = "member-primary@example.com",
                        AccountId = "ws-9f31d220-8a77-4f6b-910c", PlanType = "team", IsEnabled = true,
                        FiveHourUsedPercent = 0, WeeklyUsedPercent = 16,
                        TokenExpiresAt = DateTimeOffset.UtcNow.AddDays(3).ToString("O"),
                        Windows = [new() { Id = "five-hour", ResetLabel = "4小时32分后重置" }, new() { Id = "weekly", ResetLabel = "6天18小时31分后重置" }],
                    }, isCurrent: true),
                    new(new SyncCodexAccountDto
                    {
                        Id = "c2", DisplayName = "Team-Backup", Email = "backup-member-longname@example.com",
                        AccountId = "ws-team-1234567890", PlanType = "pro", IsEnabled = true,
                        FiveHourUsedPercent = 2, WeeklyUsedPercent = 17,
                        TokenExpiresAt = DateTimeOffset.UtcNow.AddDays(9).ToString("O"),
                        Windows = [new() { Id = "five-hour", ResetLabel = "4小时30分后重置" }, new() { Id = "weekly", ResetLabel = "6天18小时30分后重置" }],
                    }, isCurrent: false),
                    new(new SyncCodexAccountDto
                    {
                        Id = "c3", DisplayName = "Go-免费", Email = "free-user@example.com",
                        AccountId = "ws-disabled-9999", PlanType = "go", IsEnabled = false,
                        TokenExpiresAt = DateTimeOffset.UtcNow.AddDays(9).ToString("O"),
                    }, isCurrent: false),
                    new(new SyncCodexAccountDto
                    {
                        Id = "c4", DisplayName = "Plus-日常", Email = "plus-user@example.com",
                        AccountId = "ws-plus-abcdef123456", PlanType = "plus", IsEnabled = true,
                        FiveHourUsedPercent = 2, WeeklyUsedPercent = 16,
                        TokenExpiresAt = DateTimeOffset.UtcNow.AddDays(1).ToString("O"),
                        Windows = [new() { Id = "five-hour", ResetLabel = "3小时33分后重置" }, new() { Id = "weekly", ResetLabel = "6天16小时52分后重置" }],
                    }, isCurrent: false),
                };

                // 准备包含真实长中文倒计时文案的多态 Antigravity (AI-Tool) 账号卡片
                var sampleGoogleRows = new List<GoogleAiToolAccountRowVm>
                {
                    new(new SyncGoogleAccountDto
                    {
                        Id = "g1", DisplayName = "AGY-Pro-主力", Email = "agy-primary@example.com",
                        SubscriptionTier = "pro", IsEnabled = false, HasDeviceProfile = true, DeviceProfileFingerprint = "11112222",
                        Windows =
                        [
                            new() { Id = "gemini-5h", Label = "Gemini 5H", UsedPercent = 12, ResetLabel = "4小时32分后重置" },
                            new() { Id = "gemini-weekly", Label = "Gemini 周配额", UsedPercent = 28, ResetLabel = "6天18小时31分后重置" },
                            new() { Id = "claude-gpt-oss", Label = "Claude/3P", UsedPercent = 15, ResetLabel = "4小时32分后重置" },
                        ],
                    }, isCurrent: true),
                    new(new SyncGoogleAccountDto
                    {
                        Id = "g2", DisplayName = "AGY-Ultra-备选", Email = "agy-ultra-longname@example.com",
                        SubscriptionTier = "ultra", IsEnabled = true, HasDeviceProfile = false,
                        Windows =
                        [
                            new() { Id = "gemini-5h", Label = "Gemini 5H", UsedPercent = 5, ResetLabel = "3小时18分后重置" },
                            new() { Id = "gemini-weekly", Label = "Gemini 周配额", UsedPercent = 42, ResetLabel = "5天11小时20分后重置" },
                        ],
                    }, isCurrent: false),
                    new(new SyncGoogleAccountDto
                    {
                        Id = "g3", DisplayName = "AGY-封禁隔离", Email = "agy-banned@example.com",
                        SubscriptionTier = "free", IsEnabled = false, DisabledByUpstream = true, HasDeviceProfile = true, DeviceProfileFingerprint = "deadbeef",
                    }, isCurrent: false),
                    new(new SyncGoogleAccountDto
                    {
                        Id = "g4", DisplayName = "AGY-他机占用", Email = "agy-other@example.com",
                        SubscriptionTier = "pro", IsEnabled = false, HasDeviceProfile = true, DeviceProfileFingerprint = "cafebabe",
                        ActiveLease = new SyncActiveLeaseDto { DeviceId = "other-pc-id", DeviceName = "OFFICE-LAPTOP", ClientId = "c-other", RemoteIp = "203.0.113.5", LeasedAt = "2027-01-02T09:00:00Z" },
                    }, isCurrent: false, localDeviceId: "local-pc-id", localClientId: "c-local"),
                    new(new SyncGoogleAccountDto
                    {
                        Id = "g5", DisplayName = "AGY-空闲可用", Email = "agy-idle@example.com",
                        SubscriptionTier = "pro", IsEnabled = false, HasDeviceProfile = true, DeviceProfileFingerprint = "1234abcd",
                    }, isCurrent: false, localDeviceId: "local-pc-id", localClientId: "c-local"),
                };

                string? previewDir = Environment.GetEnvironmentVariable("AGM_RENDER_PREVIEW_DIR");
                if (!string.IsNullOrWhiteSpace(previewDir))
                {
                    Directory.CreateDirectory(previewDir);
                    foreach (string theme in new[] { "Light", "Dark" })
                    {
                        AIToolManager.App.App.ApplyThemeResource(theme);
                        VisualTreeHelper.SetRootDpi(window, new DpiScale(1.0, 1.0));
                        window.Width = 1260;
                        window.Height = 820;
                        main.Navigate("dashboard");
                        window.UpdateLayout();
                        SaveVisualPng(window, Path.Combine(previewDir, $"dashboard-{theme.ToLowerInvariant()}-1260.png"));

                        main.Navigate("accounts");
                        main.Accounts.IsAiToolSyncEnabled = false;
                        main.Accounts.ActiveProviderTab = "antigravity";
                        window.UpdateLayout();
                        SaveVisualPng(window, Path.Combine(previewDir, $"accounts-empty-{theme.ToLowerInvariant()}-1260.png"));

                        main.Accounts.IsAiToolSyncEnabled = true;
                        main.Accounts.ActiveProviderTab = "google-aitool";
                        main.Accounts.GoogleCloud.IsConnected = true;
                        main.Accounts.GoogleCloud.IsExclusiveDesktopEnabled = true;
                        main.Accounts.GoogleCloud.ProtectionBadgeText = "✓ 桌面独占防撞车：开启";
                        main.Accounts.GoogleCloud.StatusBannerText = "已连接 AI-Tool · 共 3 个 Antigravity 账号（更新于 16:30:00）";
                        main.Accounts.GoogleCloud.CurrentActiveLabel = "当前激活：agy-primary@example.com · 指纹 #11112222";
                        main.Accounts.GoogleCloud.UsageSyncSummaryText = "日志回传：待传 0 条 · 累计 48 条 · 16:29:10";
                        main.Accounts.GoogleCloud.Accounts = new System.Collections.ObjectModel.ObservableCollection<GoogleAiToolAccountRowVm>(sampleGoogleRows);
                        main.Accounts.GoogleCloud.SearchText = "";
                        InvokeGoogleApplyFilter(main.Accounts.GoogleCloud);
                        window.UpdateLayout();
                        SaveVisualPng(window, Path.Combine(previewDir, $"google-{theme.ToLowerInvariant()}-1260.png"));

                        window.Width = 1040;
                        window.Height = 680;
                        window.UpdateLayout();
                        SaveVisualPng(window, Path.Combine(previewDir, $"google-{theme.ToLowerInvariant()}-1040.png"));

                        window.Width = 1260;
                        window.Height = 820;
                        main.Accounts.ActiveProviderTab = "codex";
                        main.Accounts.Codex.IsConnected = true;
                        main.Accounts.Codex.StatusBannerText = "已连接 AI-Tool · 共 4 个 Codex 账号（更新于 15:15:00）";
                        main.Accounts.Codex.CurrentActiveLabel = "当前激活：member-primary@example.com (ws-9f31d)";
                        main.Accounts.Codex.OfficialConfigStatusText = "✓ 本地配置：纯官方";
                        main.Accounts.Codex.UsageSyncSummaryText = "日志回传：待传 0 条 · 累计 24 条 · 15:14:30";
                        main.Accounts.Codex.Accounts = new System.Collections.ObjectModel.ObservableCollection<CodexAccountRowVm>(sampleCodexRows);
                        main.Accounts.Codex.SearchText = "";
                        InvokeCodexApplyFilter(main.Accounts.Codex);
                        window.UpdateLayout();
                        SaveVisualPng(window, Path.Combine(previewDir, $"codex-{theme.ToLowerInvariant()}-1260.png"));

                        main.Navigate("settings");
                        window.Width = 1260;
                        window.Height = 820;
                        window.UpdateLayout();
                        SaveVisualPng(window, Path.Combine(previewDir, $"settings-top-{theme.ToLowerInvariant()}-1260.png"));
                        var sv = Descendants((FrameworkElement)((ContentControl)window.FindName("ContentHost")).Content).OfType<ScrollViewer>().FirstOrDefault();
                        sv?.ScrollToVerticalOffset(520);
                        window.UpdateLayout();
                        SaveVisualPng(window, Path.Combine(previewDir, $"settings-{theme.ToLowerInvariant()}-1260.png"));
                        sv?.ScrollToTop();

                        main.Navigate("proxy");
                        window.UpdateLayout();
                        SaveVisualPng(window, Path.Combine(previewDir, $"proxy-{theme.ToLowerInvariant()}-1260.png"));

                        main.Navigate("connections");
                        window.UpdateLayout();
                        SaveVisualPng(window, Path.Combine(previewDir, $"connections-{theme.ToLowerInvariant()}-1260.png"));
                    }
                    AIToolManager.App.App.ApplyThemeResource("Dark");
                }

                foreach (double scale in new[] { 1.0, 1.25, 1.5, 1.75, 2.0 })
                {
                    VisualTreeHelper.SetRootDpi(window, new DpiScale(scale, scale));
                    window.InvalidateMeasure();
                    window.InvalidateArrange();

                    foreach (var (width, height) in new[] { (1260.0, 820.0), (1040.0, 680.0) })
                    {
                        string size = $"{width:0}×{height:0}" + (scale == 1.0 ? "" : $"@{scale * 100:0}%");
                        window.Width = width;
                        window.Height = height;

                        // 1. SettingsView 排版检查
                        main.Navigate("settings");
                        window.UpdateLayout();
                        var settingsView = (FrameworkElement)((ContentControl)window.FindName("ContentHost")).Content;
                        Assert.Equal(typeof(SettingsView), settingsView.GetType());
                        CheckViewTexts(settingsView, size, "settings", layoutProblems);

                        // 2. AccountsView -> Codex Tab（开启 AI-Tool 互斥模式：卡片态、空态、搜索无匹配态）
                        main.Navigate("accounts");
                        main.Accounts.AutoRefreshStatusText = "AI-Tool 自动刷额：每 3 分钟 · 上次 11:25:00 · 下次 11:28:00";
                        main.Accounts.IsAiToolSyncEnabled = true;
                        main.Accounts.ActiveProviderTab = "codex";
                        main.Accounts.Codex.IsConnected = true;
                        main.Accounts.Codex.StatusBannerText = "已连接 AI-Tool · 共 4 个 Codex 账号（更新于 14:55:00）";
                        main.Accounts.Codex.CurrentActiveLabel = "当前激活：member-primary@example.com (ws-9f31d)";
                        main.Accounts.Codex.OfficialConfigStatusText = "✓ 本地配置：纯官方";
                        main.Accounts.Codex.UsageSyncSummaryText = "日志回传：待传 3 条 · 累计 128 条 · 14:55:00";

                        // 2a. 卡片态（含长中文重置文案，严格断言核心标签与百分比绝不截断！）
                        main.Accounts.Codex.Accounts = new System.Collections.ObjectModel.ObservableCollection<CodexAccountRowVm>(sampleCodexRows);
                        main.Accounts.Codex.SearchText = "";
                        InvokeCodexApplyFilter(main.Accounts.Codex);
                        window.UpdateLayout();
                        var accountsView = (FrameworkElement)((ContentControl)window.FindName("ContentHost")).Content;
                        Assert.Equal(typeof(AccountsView), accountsView.GetType());
                        var visibleBlocks = Descendants(accountsView).OfType<TextBlock>().Where(t => t.IsVisible).ToList();
                        var visibleTexts = visibleBlocks.Select(TextOf).ToList();
                        Assert.Contains("当前使用", visibleTexts);
                        Assert.Contains("代理已停", visibleTexts);
                        Assert.Contains("5H 剩余", visibleTexts);
                        Assert.Contains("周配额剩余", visibleTexts);
                        Assert.Contains("6天18小时31分后重置", visibleTexts);
                        // 严防红框同类事故：5H 剩余、周配额剩余、100%、84%、长中文倒计时全部必须完整放得下，绝不能被挤成省略号
                        foreach (var keyBlock in visibleBlocks.Where(b =>
                            TextOf(b) is "5H 剩余" or "周配额剩余" or "100%" or "84%" or "83%" or "98%" or "4小时32分后重置" or "6天18小时31分后重置"))
                        {
                            if (IsWiderThanItsBox(keyBlock))
                                layoutProblems.Add($"[{size}/accounts/codex-cards] 关键配额文案「{TextOf(keyBlock)}」被挤截断（需要 {WantedWidth(keyBlock):0}px，只有 {keyBlock.RenderSize.Width:0}px）");
                        }
                        CheckViewTexts(accountsView, size, "accounts/codex-cards", layoutProblems);

                        // 2b. 搜索无匹配态
                        main.Accounts.Codex.SearchText = "no-such-account";
                        window.UpdateLayout();
                        CheckViewTexts(accountsView, size, "accounts/codex-nomatch", layoutProblems);

                        // 2c. 空态
                        main.Accounts.Codex.SearchText = "";
                        main.Accounts.Codex.Accounts = new System.Collections.ObjectModel.ObservableCollection<CodexAccountRowVm>();
                        InvokeCodexApplyFilter(main.Accounts.Codex);
                        window.UpdateLayout();
                        CheckViewTexts(accountsView, size, "accounts/codex-empty", layoutProblems);

                        // 3. AccountsView -> Antigravity (AI-Tool) 云端 Tab（卡片态 + 无匹配态 + 空态）
                        main.Accounts.ActiveProviderTab = "google-aitool";
                        main.Accounts.GoogleCloud.IsConnected = true;
                        main.Accounts.GoogleCloud.IsExclusiveDesktopEnabled = true;
                        main.Accounts.GoogleCloud.ProtectionBadgeText = "✓ 桌面独占防撞车：开启";
                        main.Accounts.GoogleCloud.StatusBannerText = "已连接 AI-Tool · 共 3 个 Antigravity 账号（更新于 16:30:00）";
                        main.Accounts.GoogleCloud.CurrentActiveLabel = "当前激活：agy-primary@example.com · 指纹 #11112222";
                        main.Accounts.GoogleCloud.UsageSyncSummaryText = "日志回传：待传 0 条 · 累计 48 条 · 16:29:10";
                        main.Accounts.GoogleCloud.Accounts = new System.Collections.ObjectModel.ObservableCollection<GoogleAiToolAccountRowVm>(sampleGoogleRows);
                        main.Accounts.GoogleCloud.SearchText = "";
                        InvokeGoogleApplyFilter(main.Accounts.GoogleCloud);
                        window.UpdateLayout();
                        var gBlocks = Descendants(accountsView).OfType<TextBlock>().Where(t => t.IsVisible).ToList();
                        var gTexts = gBlocks.Select(TextOf).ToList();
                        Assert.Contains("桌面独占", gTexts);
                        Assert.Contains("代理池运行中", gTexts);
                        Assert.Contains("空闲 · 代理已停", gTexts);
                        Assert.Contains(gTexts, t => t.StartsWith("他机使用中", StringComparison.Ordinal));
                        Assert.Contains("独立指纹 #11112222", gTexts);
                        Assert.Contains("上游封禁", gTexts);
                        Assert.DoesNotContain("同步指纹", gTexts);
                        Assert.DoesNotContain("本地", gTexts);
                        foreach (var keyBlock in gBlocks.Where(b =>
                            TextOf(b) is "Gemini 5H" or "Gemini 周配额" or "88%" or "72%" or "95%" or "58%" or "4小时32分后重置" or "6天18小时31分后重置"))
                        {
                            if (IsWiderThanItsBox(keyBlock))
                                layoutProblems.Add($"[{size}/accounts/google-cards] 关键配额文案「{TextOf(keyBlock)}」被挤截断（需要 {WantedWidth(keyBlock):0}px，只有 {keyBlock.RenderSize.Width:0}px）");
                        }
                        CheckViewTexts(accountsView, size, "accounts/google-cards", layoutProblems);

                        main.Accounts.GoogleCloud.SearchText = "no-match-xyz";
                        window.UpdateLayout();
                        CheckViewTexts(accountsView, size, "accounts/google-nomatch", layoutProblems);

                        main.Accounts.GoogleCloud.SearchText = "";
                        main.Accounts.GoogleCloud.Accounts = new System.Collections.ObjectModel.ObservableCollection<GoogleAiToolAccountRowVm>();
                        InvokeGoogleApplyFilter(main.Accounts.GoogleCloud);
                        window.UpdateLayout();
                        CheckViewTexts(accountsView, size, "accounts/google-empty", layoutProblems);
                    }
                }
            }
            finally
            {
                PresentationTraceSources.DataBindingSource.Listeners.Remove(bindingCapture);
                VisualTreeHelper.SetRootDpi(window, new DpiScale(1.0, 1.0));
                window.PrepareForExit();
                window.Close();
            }

            return (layoutProblems, bindingCapture.Messages.ToList());
        });

        Assert.True(problems.Count == 0, "排版问题：" + Environment.NewLine + string.Join(Environment.NewLine, problems));
        Assert.True(bindingErrors.Count == 0, "WPF 绑定错误：" + Environment.NewLine + string.Join(Environment.NewLine, bindingErrors));
    }

    [Fact]
    public void Workbench_shell_supports_collapsible_drawer_drawer_search_and_command_palette()
    {
        _ = Host;
        AppTestHost.RunOnUi(() =>
        {
            var window = new MainWindow();
            typeof(MainWindow).GetField("_runtimeInitialized", AppTestHost.Private)!.SetValue(window, true);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000;
            window.Top = -20000;
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.Show();
            try
            {
                var main = (MainViewModel)window.DataContext;

                // 1. 左侧单一导航栏互斥切换：展开时仅显示完整侧栏（隐藏窄图标轨），折叠时无缝切换为 44px 窄图标轨
                var sidebarDrawer = (Border)window.FindName("SidebarDrawer");
                var iconRail = (Border)window.FindName("IconRailBorder");
                Assert.True(main.IsDrawerExpanded);
                Assert.Equal(Visibility.Visible, sidebarDrawer.Visibility);
                Assert.Equal(Visibility.Collapsed, iconRail.Visibility);
                main.ToggleDrawerCommand.Execute(null);
                window.UpdateLayout();
                Assert.False(main.IsDrawerExpanded);
                Assert.Equal(Visibility.Collapsed, sidebarDrawer.Visibility);
                Assert.Equal(Visibility.Visible, iconRail.Visibility);
                Assert.Equal(44.0, iconRail.ActualWidth, 0.5);
                main.ToggleDrawerCommand.Execute(null);
                window.UpdateLayout();
                Assert.True(main.IsDrawerExpanded);
                Assert.Equal(Visibility.Visible, sidebarDrawer.Visibility);
                Assert.Equal(Visibility.Collapsed, iconRail.Visibility);

                // 2. 抽屉内搜索过滤
                main.DrawerSearchText = "代理";
                Assert.True(main.ShowDrawerNavProxy);
                Assert.False(main.ShowDrawerNavSettings);
                main.DrawerSearchText = "";
                Assert.True(main.ShowDrawerNavSettings);

                // 3. Ctrl+K 命令面板打开、过滤并执行导航命令
                main.OpenCommandPalette();
                Assert.True(main.IsCommandPaletteOpen);
                main.CommandPaletteQuery = "连接监控";
                Assert.Contains(main.FilteredPaletteCommands, c => c.Id == "nav-connections");
                var navConn = main.FilteredPaletteCommands.Single(c => c.Id == "nav-connections");
                main.ExecutePaletteCommand(navConn);
                Assert.False(main.IsCommandPaletteOpen);
                Assert.True(main.IsConnectionsPage);
            }
            finally
            {
                window.PrepareForExit();
                window.Close();
            }
        });
    }

    [Fact]
    public void Tool_row_vm_hides_duplicate_uninstalled_source_and_highlights_appropriately()
    {
        var desktopDef = AiToolCatalog.All.First(d => d.Id == "antigravity-desktop");
        var codexCliDef = AiToolCatalog.All.First(d => d.Id == "codex-cli");
        var selfDef = AiToolCatalog.All.First(d => d.Id == "aitoolmanager-self");
        var now = DateTimeOffset.UtcNow;

        var uninstalled = new AiToolRowVm(new AiToolStatusSnapshot(
            desktopDef.Id, desktopDef, false, null, null, "2.43.1", "2026-12-24",
            desktopDef.ChangelogUrl, desktopDef.OfficialDownloadUrl, false, "未安装", null, now));
        Assert.Equal("", uninstalled.InstallSourceLabel);
        Assert.True(uninstalled.IsPrimaryHighlight);
        Assert.Equal("下载安装", uninstalled.PrimaryActionLabel);

        var updatable = new AiToolRowVm(new AiToolStatusSnapshot(
            codexCliDef.Id, codexCliDef, true, @"C:\Users\demo\AppData\Roaming\npm\codex.cmd", "0.172.0", "0.180.0", null,
            codexCliDef.ChangelogUrl, codexCliDef.OfficialDownloadUrl, true, "npm", null, now));
        Assert.Equal("npm", updatable.InstallSourceLabel);
        Assert.True(updatable.IsPrimaryHighlight);
        Assert.Equal("升级", updatable.PrimaryActionLabel);

        var current = new AiToolRowVm(new AiToolStatusSnapshot(
            selfDef.Id, selfDef, true, @"C:\Apps\AIToolManager.exe", "1.0.0.21", "1.0.0.21", null,
            selfDef.ChangelogUrl, selfDef.OfficialDownloadUrl, false, "当前程序", null, now));
        Assert.Equal("当前程序", current.InstallSourceLabel);
        Assert.False(current.IsPrimaryHighlight);
        Assert.Equal("发布页", current.PrimaryActionLabel);
    }

    [Fact]
    public void Button_templates_and_settings_tool_rows_avoid_light_theme_hover_bugs_and_duplicate_labels()
    {
        _ = Host;
        AppTestHost.RunOnUi(() =>
        {
            AIToolManager.App.App.ApplyThemeResource("Light");
            var window = new MainWindow();
            typeof(MainWindow).GetField("_runtimeInitialized", AppTestHost.Private)!.SetValue(window, true);
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Left = -20000;
            window.Top = -20000;
            window.ShowInTaskbar = false;
            window.ShowActivated = false;
            window.Show();
            try
            {
                // 1. 验证 Controls.xaml 中各语义按钮模板互不串色（BtnDanger / BtnSuccessSoftCompact 绝不引用 Brush.PrimaryHover）
                var btnPrimary = (Style)Application.Current.FindResource("BtnPrimary");
                var btnPrimaryCompact = (Style)Application.Current.FindResource("BtnPrimaryCompact");
                var btnSecondary = (Style)Application.Current.FindResource("BtnSecondary");
                var btnCompact = (Style)Application.Current.FindResource("BtnCompact");
                var btnDanger = (Style)Application.Current.FindResource("BtnDanger");
                var btnSuccessSoftCompact = (Style)Application.Current.FindResource("BtnSuccessSoftCompact");

                var primaryTemplate = GetTemplate(btnPrimary);
                var secondaryTemplate = GetTemplate(btnSecondary);
                var dangerTemplate = GetTemplate(btnDanger);
                var successTemplate = GetTemplate(btnSuccessSoftCompact);

                Assert.Same(primaryTemplate, GetTemplate(btnPrimaryCompact));
                Assert.Same(secondaryTemplate, GetTemplate(btnCompact));
                Assert.NotSame(primaryTemplate, dangerTemplate);
                Assert.NotSame(primaryTemplate, successTemplate);
                Assert.NotSame(secondaryTemplate, successTemplate);

                Assert.True(TemplateHasMouseOverBrush(dangerTemplate, "Brush.ErrorHover"),
                    "BtnDanger 的 IsMouseOver 触发器必须使用 Brush.ErrorHover");
                Assert.False(TemplateHasMouseOverBrush(dangerTemplate, "Brush.PrimaryHover"),
                    "BtnDanger 绝不能继承 Brush.PrimaryHover");
                Assert.True(TemplateHasMouseOverBrush(successTemplate, "Brush.SuccessSoftHover"),
                    "BtnSuccessSoftCompact 的 IsMouseOver 触发器必须使用 Brush.SuccessSoftHover");
                Assert.False(TemplateHasMouseOverBrush(successTemplate, "Brush.PrimaryHover"),
                    "BtnSuccessSoftCompact 绝不能继承 Brush.PrimaryHover");

                // 2. 渲染浅色模式 SettingsView 的工具列表，覆盖未安装、可升级、已最新三种行状态
                var desktopDef = AiToolCatalog.All.First(d => d.Id == "antigravity-desktop");
                var codexCliDef = AiToolCatalog.All.First(d => d.Id == "codex-cli");
                var selfDef = AiToolCatalog.All.First(d => d.Id == "aitoolmanager-self");
                var now = DateTimeOffset.UtcNow;

                var main = (MainViewModel)window.DataContext;
                main.Settings.ToolUpdates.ApplySnapshots(new[]
                {
                    new AiToolStatusSnapshot(
                        desktopDef.Id, desktopDef, false, null, null, "2.43.1", "2026-12-24",
                        desktopDef.ChangelogUrl, desktopDef.OfficialDownloadUrl, false, "未安装", null, now),
                    new AiToolStatusSnapshot(
                        codexCliDef.Id, codexCliDef, true, @"C:\Users\demo\AppData\Roaming\npm\codex.cmd", "0.172.0", "0.180.0", null,
                        codexCliDef.ChangelogUrl, codexCliDef.OfficialDownloadUrl, true, "npm", null, now),
                    new AiToolStatusSnapshot(
                        selfDef.Id, selfDef, true, @"C:\Apps\AIToolManager.exe", "1.0.0.21", "1.0.0.21", null,
                        selfDef.ChangelogUrl, selfDef.OfficialDownloadUrl, false, "当前程序", null, now),
                });

                main.Navigate("settings");
                window.UpdateLayout();
                var settingsView = (FrameworkElement)((ContentControl)window.FindName("ContentHost")).Content;
                Assert.Equal(typeof(SettingsView), settingsView.GetType());

                var visibleButtons = Descendants(settingsView).OfType<Button>().Where(b => b.IsVisible).ToList();
                var installBtn = visibleButtons.Single(b => Equals(b.Content, "下载安装"));
                var upgradeBtn = visibleButtons.Single(b => Equals(b.Content, "升级"));
                var releaseBtn = visibleButtons.Single(b => Equals(b.Content, "发布页"));

                Assert.Same(btnPrimaryCompact, installBtn.Style);
                Assert.Same(primaryTemplate, installBtn.Template);
                Assert.Same(btnPrimaryCompact, upgradeBtn.Style);
                Assert.Same(primaryTemplate, upgradeBtn.Template);
                Assert.Same(btnCompact, releaseBtn.Style);
                Assert.Same(secondaryTemplate, releaseBtn.Template);

                // 操作按钮本身及其直接操作区 StackPanel 不得挂载 RowTooltip，避免悬停按钮时弹出描述浮层遮挡按钮
                foreach (var btn in new[] { installBtn, upgradeBtn, releaseBtn })
                {
                    Assert.Null(btn.ToolTip);
                    if (VisualTreeHelper.GetParent(btn) is FrameworkElement parentPanel)
                        Assert.Null(parentPanel.ToolTip);
                }

                // 未安装工具行（Antigravity Desktop）的可见文本中，"未安装" 仅允许在状态徽章和版本摘要各出现一次，绝不能再重复来源标签
                var rowItemsControl = Descendants(settingsView).OfType<ItemsControl>()
                    .Single(ic => ic.Items.OfType<AiToolRowVm>().Any(r => r.Id == "antigravity-desktop"));
                var container = (DependencyObject)rowItemsControl.ItemContainerGenerator.ContainerFromIndex(0);
                var rowVisibleTexts = Descendants(container).OfType<TextBlock>()
                    .Where(t => t.IsVisible)
                    .Select(TextOf)
                    .ToList();
                Assert.Single(rowVisibleTexts, t => t == "未安装");
                Assert.Single(rowVisibleTexts, t => t.StartsWith("未安装 · 最新", StringComparison.Ordinal));
                Assert.True(rowVisibleTexts.Count(t => t.Contains("未安装", StringComparison.Ordinal) && t != "未安装") == 1);
            }
            finally
            {
                AIToolManager.App.App.ApplyThemeResource("Dark");
                window.PrepareForExit();
                window.Close();
            }
        });
    }

    [Fact]
    public async Task Google_and_codex_multi_device_lease_badges_and_conflict_prompts_work_properly()
    {
        // 1. 验证 Antigravity 4 态隔离徽章不会再把所有停用代理账号误标为「桌面独占」
        var idle = new GoogleAiToolAccountRowVm(
            new SyncGoogleAccountDto { Id = "g-idle", DisplayName = "Idle", IsEnabled = false },
            isCurrent: false, localDeviceId: "dev-local", localClientId: "cli-1");
        Assert.Equal("muted", idle.IsolationKind);
        Assert.Equal("空闲 · 代理已停", idle.IsolationBadgeText);

        var current = new GoogleAiToolAccountRowVm(
            new SyncGoogleAccountDto { Id = "g-cur", DisplayName = "Cur", IsEnabled = false },
            isCurrent: true, localDeviceId: "dev-local", localClientId: "cli-1");
        Assert.Equal("success", current.IsolationKind);
        Assert.Equal("桌面独占", current.IsolationBadgeText);

        var proxyActive = new GoogleAiToolAccountRowVm(
            new SyncGoogleAccountDto { Id = "g-proxy", DisplayName = "Proxy", IsEnabled = true },
            isCurrent: false, localDeviceId: "dev-local", localClientId: "cli-1");
        Assert.Equal("warning", proxyActive.IsolationKind);
        Assert.Equal("代理池运行中", proxyActive.IsolationBadgeText);

        var otherDevice = new GoogleAiToolAccountRowVm(
            new SyncGoogleAccountDto
            {
                Id = "g-other", DisplayName = "Other", IsEnabled = false,
                ActiveLease = new SyncActiveLeaseDto { DeviceId = "dev-other", DeviceName = "PC-B", ClientId = "cli-1" },
            },
            isCurrent: false, localDeviceId: "dev-local", localClientId: "cli-1");
        Assert.Equal("error", otherDevice.IsolationKind);
        Assert.True(otherDevice.IsLeasedByOtherDevice);
        Assert.Equal("他机使用中 · PC-B", otherDevice.IsolationBadgeText);

        // 2. 验证切号前风控弹窗拦截：取消时绝不发起 /lease；代理池活跃且关闭桌面独占时也会弹窗拦截
        _ = Host;
        var origSync = SnapshotSyncConfig(AppServices.Config.AiToolSync);
        try
        {
            AppServices.Config.AiToolSync = new AiToolSyncConfig
            {
                Enabled = true,
                BaseUrl = "http://127.0.0.1:1",
                ClientId = "cli-1",
                DeviceId = "dev-local",
                ProtectedSyncToken = SyncTokenProtector.Protect("atsync_testkey1.secretvalue123"),
                ExclusiveDesktopGoogleLease = false,
            };

            var googleVm = AppTestHost.RunOnUi(() => new GoogleAiToolAccountsViewModel());
            try
            {
                int promptCount = 0;
                string lastTitle = "";
                googleVm.ConfirmRiskySwitch = (title, _) => { promptCount++; lastTitle = title; return false; };

                await googleVm.SwitchGoogleAccountAsync(otherDevice);
                Assert.Equal(1, promptCount);
                Assert.Contains("多机并发风险警告", lastTitle);

                await googleVm.SwitchGoogleAccountAsync(proxyActive);
                Assert.Equal(2, promptCount);
                Assert.Contains("代理池并发风险警告", lastTitle);
            }
            finally
            {
                googleVm.Dispose();
            }

            var codexOther = new CodexAccountRowVm(
                new SyncCodexAccountDto
                {
                    Id = "c-other", DisplayName = "CodexOther", IsEnabled = true,
                    ActiveLease = new SyncActiveLeaseDto { DeviceId = "dev-other", DeviceName = "PC-B", ClientId = "cli-1" },
                },
                isCurrent: false, localDeviceId: "dev-local", localClientId: "cli-1");
            Assert.True(codexOther.IsLeasedByOtherDevice);
            Assert.Equal("他机使用中 · PC-B", codexOther.OtherDeviceLeaseBadgeText);

            var codexVm = AppTestHost.RunOnUi(() => new CodexAccountsViewModel());
            try
            {
                int codexPrompts = 0;
                codexVm.ConfirmRiskySwitch = (_, _) => { codexPrompts++; return false; };
                await codexVm.SwitchCodexAccountAsync(codexOther);
                Assert.Equal(1, codexPrompts);
            }
            finally
            {
                codexVm.Dispose();
            }
        }
        finally
        {
            AppServices.Config.AiToolSync = origSync;
        }
    }

    [Fact]
    public async Task Dashboard_in_ai_tool_mode_displays_live_cloud_quotas_not_stale_local_store()
    {
        _ = Host;
        var origSync = SnapshotSyncConfig(AppServices.Config.AiToolSync);
        var origAccounts = AppServices.AccountStore.ListAll().ToList();
        try
        {
            // 写入一份陈旧本地配额（1% / 53%），复现截图中首页错显旧配额的 bug
            var stale = new Core.Accounts.Models.Account
            {
                Id = "local-stale-3",
                Email = "live3@example.com",
                Name = "StaleName",
                SubscriptionTier = "PRO",
                QuotaGroups =
                [
                    new Core.Accounts.Models.QuotaGroup
                    {
                        DisplayName = "Gemini Models",
                        Buckets =
                        [
                            new Core.Accounts.Models.QuotaBucket { BucketId = "gemini-5h", Window = "5h", RemainingFraction = 0.01 },
                            new Core.Accounts.Models.QuotaBucket { BucketId = "gemini-weekly", Window = "weekly", RemainingFraction = 0.53 },
                        ],
                    },
                ],
            };
            AppServices.AccountStore.Save(stale);

            AppServices.Config.AiToolSync = new AiToolSyncConfig
            {
                Enabled = true,
                BaseUrl = "http://127.0.0.1:1",
                ClientId = "cli-live",
                DeviceId = "dev-live",
                CurrentGoogleAiToolAccountId = "cloud-3",
                CurrentGoogleEmail = "live3@example.com",
            };

            var cloudList = new List<SyncGoogleAccountDto>
            {
                MakeLiveGoogle("cloud-1", "GeminiPro1", "live1@example.com", 0, 0),
                MakeLiveGoogle("cloud-2", "GeminiPro2", "live2@example.com", 83, 21),
                MakeLiveGoogle("cloud-3", "GeminiPro3", "live3@example.com", 0, 0),
                MakeLiveGoogle("cloud-4", "GeminiPro4", "live4@example.com", 38, 9),
                MakeLiveGoogle("cloud-5", "GeminiPro5", "live5@example.com", 0, 0),
            };

            var dashVm = AppTestHost.RunOnUi(() => new DashboardViewModel());
            try
            {
                dashVm.CloudGoogleAccountsProvider = () => cloudList;
                await dashVm.RefreshAsync();

                // 算力池均值应基于云端实时 5 个号（5H: (100+17+100+62+100)/5 = 75.8 ≈ 76；周: (100+79+100+91+100)/5 = 94）
                Assert.InRange(dashVm.GeminiPool.FiveHourPct, 75.0, 76.5);
                Assert.InRange(dashVm.GeminiPool.WeeklyPct, 93.5, 94.5);
                Assert.NotNull(dashVm.CurrentAccountRow);
                Assert.Equal(100, dashVm.CurrentAccountRow!.Gemini5hPct);
                Assert.Equal(100, dashVm.CurrentAccountRow.GeminiWeeklyPct);
                Assert.Equal("GeminiPro3", dashVm.CurrentAccountRow.DisplayName);
            }
            finally
            {
                dashVm.Dispose();
            }
        }
        finally
        {
            AppServices.Config.AiToolSync = origSync;
            try { AppServices.AccountStore.Delete("local-stale-3"); } catch { }
            foreach (var a in origAccounts)
            {
                try { AppServices.AccountStore.Save(a); } catch { }
            }
        }
    }

    private static SyncGoogleAccountDto MakeLiveGoogle(string id, string name, string email, double g5Used, double gWkUsed) => new()
    {
        Id = id,
        DisplayName = name,
        Email = email,
        SubscriptionTier = "pro",
        IsEnabled = false,
        Windows =
        [
            new SyncQuotaWindowDto { Id = "gemini-5h", UsedPercent = g5Used },
            new SyncQuotaWindowDto { Id = "gemini-weekly", UsedPercent = gWkUsed },
            new SyncQuotaWindowDto { Id = "claude-gpt-oss", UsedPercent = 0 },
        ],
    };

    private static ControlTemplate GetTemplate(Style style)
    {
        for (Style? cur = style; cur is not null; cur = cur.BasedOn)
        {
            var setter = cur.Setters.OfType<Setter>().FirstOrDefault(s => s.Property == Control.TemplateProperty);
            if (setter?.Value is ControlTemplate tpl)
                return tpl;
        }
        throw new InvalidOperationException("Style has no ControlTemplate");
    }

    private static bool TemplateHasMouseOverBrush(ControlTemplate template, string resourceKey)
    {
        foreach (var trigger in template.Triggers.OfType<Trigger>())
        {
            if (trigger.Property != UIElement.IsMouseOverProperty || trigger.Value is not true) continue;
            foreach (var setter in trigger.Setters.OfType<Setter>())
            {
                if (setter.Property != Border.BackgroundProperty && setter.Property != Border.BorderBrushProperty) continue;
                if (setter.Value is DynamicResourceExtension dre && Equals(dre.ResourceKey, resourceKey))
                    return true;
            }
        }
        return false;
    }

    private static void SaveVisualPng(FrameworkElement visual, string filePath)
    {
        int w = Math.Max(1, (int)Math.Ceiling(visual.ActualWidth));
        int h = Math.Max(1, (int)Math.Ceiling(visual.ActualHeight));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(filePath);
        encoder.Save(fs);
    }

    private static void InvokeCodexApplyFilter(CodexAccountsViewModel vm)
    {
        typeof(CodexAccountsViewModel).GetMethod("ApplyFilter", AppTestHost.Private)!.Invoke(vm, null);
    }

    private static void InvokeGoogleApplyFilter(GoogleAiToolAccountsViewModel vm)
    {
        typeof(GoogleAiToolAccountsViewModel).GetMethod("ApplyFilter", AppTestHost.Private)!.Invoke(vm, null);
    }

    private static AiToolSyncConfig SnapshotSyncConfig(AiToolSyncConfig? src)
    {
        if (src is null) return new AiToolSyncConfig();
        return JsonSerializer.Deserialize<AiToolSyncConfig>(JsonSerializer.Serialize(src)) ?? new AiToolSyncConfig();
    }

    // ---- 本地回环 Mock AI-Tool 同步服务器（严格校验 HMAC-SHA256 签名）----

    private static MockAiToolServer StartMockAiToolServer(
        Dictionary<string, (string ClientId, string ClientName)> expectedTokens,
        Action<string, string?, string>? onRequest = null,
        Action? onQuotaRefresh = null,
        Action<string>? onCodexQuotaRefresh = null,
        Action<string>? onGoogleQuotaRefresh = null,
        Action<IReadOnlyList<string>>? onUsageUpload = null)
    {
        var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        int port = ((IPEndPoint)tcp.LocalEndpoint).Port;
        tcp.Stop();

        var listener = new HttpListener();
        string prefix = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(prefix);
        listener.Start();

        var cts = new CancellationTokenSource();
        var loop = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync().ConfigureAwait(false); }
                catch { break; }

                try
                {
                    using var ms = new MemoryStream();
                    await ctx.Request.InputStream.CopyToAsync(ms).ConfigureAwait(false);
                    byte[] body = ms.ToArray();

                    string authHeader = ctx.Request.Headers["Authorization"] ?? "";
                    string token = authHeader.StartsWith("Bearer ", StringComparison.Ordinal) ? authHeader["Bearer ".Length..].Trim() : "";
                    string ts = ctx.Request.Headers["X-Sync-Timestamp"] ?? "";
                    string nonce = ctx.Request.Headers["X-Sync-Nonce"] ?? "";
                    string sig = ctx.Request.Headers["X-Sync-Signature"] ?? "";
                    string? clientIdHeader = ctx.Request.Headers["X-Sync-Client-Id"];
                    string pathAndQuery = ctx.Request.RawUrl ?? "/";

                    onRequest?.Invoke(pathAndQuery, clientIdHeader, Encoding.UTF8.GetString(body));

                    if (!expectedTokens.TryGetValue(token, out var clientInfo))
                    {
                        await WriteJsonAsync(ctx.Response, 401, """{"success":false,"errorCode":"invalid_token","message":"invalid token"}""");
                        continue;
                    }
                    if (!string.IsNullOrWhiteSpace(clientIdHeader) && !string.Equals(clientIdHeader, clientInfo.ClientId, StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteJsonAsync(ctx.Response, 403, """{"success":false,"errorCode":"client_id_mismatch","message":"client id mismatch"}""");
                        continue;
                    }
                    string expectedSig = AiToolSyncClient.ComputeSignatureHex(token, ctx.Request.HttpMethod, pathAndQuery, ts, nonce, body);
                    if (!string.Equals(expectedSig, sig, StringComparison.OrdinalIgnoreCase))
                    {
                        await WriteJsonAsync(ctx.Response, 401, """{"success":false,"errorCode":"invalid_signature","message":"bad hmac signature"}""");
                        continue;
                    }

                    if (ctx.Request.HttpMethod == "GET" && pathAndQuery == "/sync/v1/ping")
                    {
                        await WriteJsonAsync(ctx.Response, 200, JsonSerializer.Serialize(new
                        {
                            success = true,
                            data = new
                            {
                                ok = true,
                                clientId = clientInfo.ClientId,
                                clientName = clientInfo.ClientName,
                                scopes = new[] { "codex:read", "codex:lease", "codex:report", "codex:usage" },
                                serverTime = "2026-12-29T07:00:00Z",
                            },
                        }));
                    }
                    else if (ctx.Request.HttpMethod == "GET" && pathAndQuery == "/sync/v1/codex/accounts")
                    {
                        await WriteJsonAsync(ctx.Response, 200, """
                            {"success":true,"data":{"accounts":[
                                {"id":"codex-ok","displayName":"alpha@example.com","email":"alpha@example.com","accountId":"ws-alpha-001","planType":"pro","linkedSiteId":"site-alpha","isEnabled":true,"requiresReauth":false,"isQuotaCooling":false,"fiveHourUsedPercent":23.4,"weeklyUsedPercent":40.0,"windows":[{"id":"five-hour","resetLabel":"3h 10m"},{"id":"weekly","resetLabel":"4d 2h"}]},
                                {"id":"codex-cool","displayName":"cool@example.com","email":"cool@example.com","accountId":"ws-cool-002","planType":"plus","linkedSiteId":"site-cool","isEnabled":true,"requiresReauth":false,"isQuotaCooling":true,"fiveHourUsedPercent":100,"weeklyUsedPercent":95},
                                {"id":"codex-reauth","displayName":"reauth@example.com","email":"reauth@example.com","accountId":"ws-reauth-003","planType":"plus","linkedSiteId":"site-reauth","isEnabled":true,"requiresReauth":true,"isQuotaCooling":false},
                                {"id":"codex-disabled","displayName":"disabled@example.com","email":"disabled@example.com","accountId":"ws-disabled-004","planType":"free","linkedSiteId":"site-dis","isEnabled":false,"requiresReauth":false,"isQuotaCooling":false}
                            ]}}
                            """);
                    }
                    else if (ctx.Request.HttpMethod == "POST" && pathAndQuery == "/sync/v1/codex/accounts/codex-ok/lease")
                    {
                        await WriteJsonAsync(ctx.Response, 200, """
                            {"success":true,"data":{"id":"codex-ok","displayName":"alpha@example.com","email":"alpha@example.com","accountId":"ws-alpha-001","planType":"pro","linkedSiteId":"site-alpha","accessToken":"at-e2e-ok","refreshToken":"rt-e2e-ok","idToken":"id-e2e-ok","refreshed":false}}
                            """);
                    }
                    else if (ctx.Request.HttpMethod == "POST"
                        && pathAndQuery.StartsWith("/sync/v1/codex/accounts/", StringComparison.Ordinal)
                        && pathAndQuery.EndsWith("/refresh-quota", StringComparison.Ordinal))
                    {
                        string acctId = pathAndQuery["/sync/v1/codex/accounts/".Length..^"/refresh-quota".Length];
                        onQuotaRefresh?.Invoke();
                        onCodexQuotaRefresh?.Invoke(acctId);
                        await WriteJsonAsync(ctx.Response, 200, JsonSerializer.Serialize(new
                        {
                            success = true,
                            data = new
                            {
                                accountId = acctId,
                                planType = "pro",
                                fiveHourUsedPercent = 20.0,
                                weeklyUsedPercent = 38.0,
                                windows = new[] { new { id = "five-hour", resetLabel = "3h 05m" } },
                                checkedAt = "2026-12-29T07:01:00Z",
                            },
                        }));
                    }
                    else if (ctx.Request.HttpMethod == "GET" && pathAndQuery == "/sync/v1/google/accounts")
                    {
                        await WriteJsonAsync(ctx.Response, 200, """
                            {"success":true,"data":{"accounts":[
                                {"id":"google-ok","displayName":"AGY-Alpha","email":"agy-alpha@example.com","accountKind":"Antigravity","subscriptionTier":"pro","linkedSiteId":"site-g1","isEnabled":false,"requiresReauth":false,"disabledByUpstream":false,"hasDeviceProfile":true,"deviceProfileFingerprint":"11112222","windows":[{"id":"gemini-5h","label":"Gemini 5H","usedPercent":10,"resetLabel":"4h 10m"}]},
                                {"id":"google-banned","displayName":"AGY-Banned","email":"agy-banned@example.com","accountKind":"Antigravity","subscriptionTier":"free","linkedSiteId":"site-g2","isEnabled":false,"requiresReauth":false,"disabledByUpstream":true,"hasDeviceProfile":true,"deviceProfileFingerprint":"deadbeef"}
                            ]}}
                            """);
                    }
                    else if (ctx.Request.HttpMethod == "POST"
                        && pathAndQuery.StartsWith("/sync/v1/google/accounts/", StringComparison.Ordinal)
                        && pathAndQuery.EndsWith("/refresh-quota", StringComparison.Ordinal))
                    {
                        string acctId = pathAndQuery["/sync/v1/google/accounts/".Length..^"/refresh-quota".Length];
                        onGoogleQuotaRefresh?.Invoke(acctId);
                        await WriteJsonAsync(ctx.Response, 200, JsonSerializer.Serialize(new
                        {
                            success = true,
                            data = new
                            {
                                accountId = acctId,
                                planType = "pro",
                                windows = new[] { new { id = "gemini-5h", label = "Gemini 5H", usedPercent = 12, resetLabel = "4h 05m" } },
                                checkedAt = "2026-12-29T07:01:00Z",
                            },
                        }));
                    }
                    else if (ctx.Request.HttpMethod == "POST" && pathAndQuery == "/sync/v1/codex/usage-logs")
                    {
                        using var doc = JsonDocument.Parse(body);
                        var keys = doc.RootElement.GetProperty("entries").EnumerateArray()
                            .Select(e => e.GetProperty("eventKey").GetString() ?? "")
                            .Where(k => k.Length > 0)
                            .ToList();
                        onUsageUpload?.Invoke(keys);
                        await WriteJsonAsync(ctx.Response, 200, JsonSerializer.Serialize(new
                        {
                            success = true,
                            data = new { inserted = keys.Count, duplicates = 0, skipped = 0 },
                        }));
                    }
                    else
                    {
                        await WriteJsonAsync(ctx.Response, 404, """{"success":false,"message":"not found"}""");
                    }
                }
                catch
                {
                    try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
                }
            }
        });

        return new MockAiToolServer($"http://127.0.0.1:{port}", listener, cts, loop);
    }

    private static async Task WriteJsonAsync(HttpListenerResponse resp, int statusCode, string json)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        resp.StatusCode = statusCode;
        resp.ContentType = "application/json; charset=utf-8";
        resp.ContentLength64 = bytes.Length;
        await resp.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        resp.Close();
    }

    private sealed class MockAiToolServer(string baseUrl, HttpListener listener, CancellationTokenSource cts, Task loop) : IDisposable
    {
        public string BaseUrl { get; } = baseUrl;

        public void Dispose()
        {
            try { cts.Cancel(); } catch { }
            try { listener.Stop(); } catch { }
            try { listener.Close(); } catch { }
            try { loop.Wait(TimeSpan.FromSeconds(2)); } catch { }
            cts.Dispose();
        }
    }

    // ---- WPF 排版与 Binding 错误检查辅助（与 EnhancementAppTests 一致）----

    private static readonly PropertyInfo PreviousConstraintProperty =
        typeof(UIElement).GetProperty("PreviousConstraint", AppTestHost.Private)!;

    private static void CheckViewTexts(FrameworkElement view, string size, string where, List<string> problems)
    {
        if (view.ActualWidth <= 700 || view.ActualHeight <= 500)
            problems.Add($"[{size}/{where}] 页面可用排版空间不足：{view.ActualWidth:0}×{view.ActualHeight:0}");

        foreach (var text in Descendants(view).OfType<TextBlock>())
        {
            if (!text.IsVisible || text.ActualWidth <= 0 || text.ActualHeight <= 0) continue;
            string content = TextOf(text);
            if (content.Length == 0) continue;
            CollectClipping(text, view, problems, size, where);
            if (text.TextWrapping == TextWrapping.NoWrap && text.TextTrimming == TextTrimming.None && IsWiderThanItsBox(text))
                problems.Add($"[{size}/{where}] 不换行的文字「{content}」放不下，会被裁掉（需要 {WantedWidth(text):0}px，只有 {text.RenderSize.Width:0}px）");
        }
    }

    private static void CollectClipping(FrameworkElement element, FrameworkElement scope, List<string> problems, string size, string where)
    {
        Rect bounds = BoundsIn(element, scope);
        for (DependencyObject? current = VisualTreeHelper.GetParent(element); current is not null && current is not ScrollContentPresenter; current = VisualTreeHelper.GetParent(current))
        {
            if (current is not FrameworkElement ancestor) continue;
            // VirtualizingPanel 是 ListBox 的垂直滚动视口容器：仍严格检查水平不溢出，但允许列表项滚到垂直视口之外
            if (ancestor is VirtualizingPanel)
            {
                Rect vpBounds = BoundsIn(ancestor, scope);
                if (bounds.Left < vpBounds.Left - PixelTolerance || bounds.Right > vpBounds.Right + PixelTolerance)
                {
                    problems.Add($"[{size}/{where}] 「{TextOrType(element)}」水平伸出了 {ancestor.GetType().Name} 范围（X:{bounds.Left:0.#}–{bounds.Right:0.#} vs {vpBounds.Left:0.#}–{vpBounds.Right:0.#}）");
                }
                return;
            }
            if (IsSqueezed(ancestor))
            {
                problems.Add($"[{size}/{where}] 「{TextOrType(element)}」被裁切：{ancestor.GetType().Name} 需要 {WantedWidth(ancestor):0.#}×{WantedHeight(ancestor):0.#}，实际只拿到 {ancestor.RenderSize.Width:0.#}×{ancestor.RenderSize.Height:0.#}");
                return;
            }
            Rect ancestorBounds = BoundsIn(ancestor, scope);
            if (bounds.Left < ancestorBounds.Left - PixelTolerance || bounds.Right > ancestorBounds.Right + PixelTolerance
                || bounds.Top < ancestorBounds.Top - PixelTolerance || bounds.Bottom > ancestorBounds.Bottom + PixelTolerance)
            {
                problems.Add($"[{size}/{where}] 「{TextOrType(element)}」伸出了 {ancestor.GetType().Name} 范围（X:{bounds.Left:0.#}–{bounds.Right:0.#} vs {ancestorBounds.Left:0.#}–{ancestorBounds.Right:0.#}, Y:{bounds.Top:0.#}–{bounds.Bottom:0.#} vs {ancestorBounds.Top:0.#}–{ancestorBounds.Bottom:0.#}）");
                return;
            }
            if (ReferenceEquals(ancestor, scope)) break;
        }
    }

    private static bool IsWiderThanItsBox(TextBlock text)
    {
        double arranged = text.RenderSize.Width;
        var constraint = (Size?)PreviousConstraintProperty.GetValue(text);
        text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        bool wider = WantedWidth(text) > arranged + 0.5;
        if (constraint is { } original) text.Measure(original);
        else text.InvalidateMeasure();
        return wider;
    }

    private static bool IsSqueezed(FrameworkElement element) =>
        element.RenderSize.Width + 0.5 < WantedWidth(element) || element.RenderSize.Height + 0.5 < WantedHeight(element);

    private static double WantedWidth(FrameworkElement element) => element.DesiredSize.Width - element.Margin.Left - element.Margin.Right;
    private static double WantedHeight(FrameworkElement element) => element.DesiredSize.Height - element.Margin.Top - element.Margin.Bottom;
    private static Rect BoundsIn(FrameworkElement element, Visual ancestor) => element.TransformToAncestor(ancestor).TransformBounds(new Rect(element.RenderSize));
    private static string TextOrType(FrameworkElement element) => element is TextBlock tb ? TextOf(tb) : element.GetType().Name;

    private static string TextOf(TextBlock text)
    {
        if (text.Text.Length > 0) return text.Text;
        var sb = new StringBuilder();
        foreach (var run in text.Inlines.OfType<System.Windows.Documents.Run>()) sb.Append(run.Text);
        return sb.ToString();
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var d in Descendants(child)) yield return d;
        }
    }

    private sealed class BindingTraceListener : TraceListener
    {
        public List<string> Messages { get; } = new();
        public override void Write(string? message) { }
        public override void WriteLine(string? message)
        {
            if (string.IsNullOrWhiteSpace(message)) return;
            if (message.Contains("Error:", StringComparison.OrdinalIgnoreCase))
                Messages.Add(message.Trim());
        }
    }
}
