using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Core.Accounts.AiToolSync;
using Core.Accounts.GoogleApi;
using Core.Accounts.Models;
using Core.Accounts.OAuth;
using Core.Accounts.Quota;
using Core.Accounts.Storage;
using Core.Accounts.Warmup;
using Core.Common.Config;
using Xunit;

namespace Core.Accounts.Tests;

public class QuotaWarmupTests : IDisposable
{
    private readonly string _tempDir;

    public QuotaWarmupTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"aitoolmgr-warmup-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void PromptGenerator_ProducesSimpleNonNegativeArithmeticPrompt()
    {
        var rng = new Random(42);
        var regex = new Regex(@"(\d+)\s*([+-])\s*(\d+)\s*=\s*\?");
        for (int i = 0; i < 40; i++)
        {
            string prompt = WarmupPromptGenerator.GenerateArithmeticPrompt(rng);
            Assert.Contains("only the number", prompt, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("no tools", prompt, StringComparison.OrdinalIgnoreCase);

            var m = regex.Match(prompt);
            Assert.True(m.Success, $"Unexpected prompt format: {prompt}");
            int a = int.Parse(m.Groups[1].Value);
            string op = m.Groups[2].Value;
            int b = int.Parse(m.Groups[3].Value);
            if (op == "-")
                Assert.True(a >= b, $"Subtraction should be non-negative: {prompt}");
        }
    }

    [Fact]
    public void ParseScheduledTimes_DeduplicatesSortsAndSkipsInvalid()
    {
        var parsed = WarmupPromptGenerator.ParseScheduledTimes("18:00, 8:30; invalid, 13:15，08:30 25:99");
        Assert.Equal(new[] { new TimeOnly(8, 30), new TimeOnly(13, 15), new TimeOnly(18, 0) }, parsed);
    }

    [Fact]
    public void PolicyEvaluator_ScopeFiltering_RespectsDesktopOnlySelectedAllAndHealth()
    {
        var localHealthy = new WarmupAccountCandidate { Id = "l1", Provider = WarmupProviderKind.Antigravity, DisplayName = "Local", IsAiToolManaged = false, IsHealthy = true };
        var cloudDesktop = new WarmupAccountCandidate { Id = "c1", Provider = WarmupProviderKind.Antigravity, DisplayName = "CloudDesk", IsAiToolManaged = true, IsProxyActiveInAiTool = false, IsHealthy = true };
        var cloudProxy = new WarmupAccountCandidate { Id = "c2", Provider = WarmupProviderKind.Antigravity, DisplayName = "CloudProxy", IsAiToolManaged = true, IsProxyActiveInAiTool = true, IsHealthy = true };
        var banned = new WarmupAccountCandidate { Id = "c3", Provider = WarmupProviderKind.Antigravity, DisplayName = "Banned", IsAiToolManaged = true, IsProxyActiveInAiTool = false, IsHealthy = false };

        Assert.True(WarmupPolicyEvaluator.IsAccountEligibleByScope(localHealthy, AntigravityWarmupConfig.ScopeDesktopOnly, null));
        Assert.True(WarmupPolicyEvaluator.IsAccountEligibleByScope(cloudDesktop, AntigravityWarmupConfig.ScopeDesktopOnly, null));
        Assert.False(WarmupPolicyEvaluator.IsAccountEligibleByScope(cloudProxy, AntigravityWarmupConfig.ScopeDesktopOnly, null));
        Assert.False(WarmupPolicyEvaluator.IsAccountEligibleByScope(banned, AntigravityWarmupConfig.ScopeDesktopOnly, null));

        Assert.True(WarmupPolicyEvaluator.IsAccountEligibleByScope(cloudProxy, AntigravityWarmupConfig.ScopeSelected, new[] { "c2" }));
        Assert.False(WarmupPolicyEvaluator.IsAccountEligibleByScope(cloudDesktop, AntigravityWarmupConfig.ScopeSelected, new[] { "c2" }));

        Assert.True(WarmupPolicyEvaluator.IsAccountEligibleByScope(cloudProxy, AntigravityWarmupConfig.ScopeAll, null));
        Assert.False(WarmupPolicyEvaluator.IsAccountEligibleByScope(banned, AntigravityWarmupConfig.ScopeAll, null));
    }

    [Fact]
    public void PolicyEvaluator_QuotaResetDetection_BaselineResetAndCooldown()
    {
        var cfg = new AntigravityWarmupConfig { TriggerOnWeeklyReset = true, TriggerOnFiveHourReset = false, CooldownMinutes = 60 };
        var track = new WarmupAccountTrackState();
        var t0 = new DateTimeOffset(2027, 1, 2, 10, 0, 0, TimeSpan.Zero);

        // 1. 首次观测仅建基线，不触发
        var snap1 = new WarmupPoolSnapshot("gemini", true, 40, t0.AddHours(2), true, 30, t0.AddHours(1));
        Assert.Null(WarmupPolicyEvaluator.EvaluateQuotaResetTrigger(snap1, track, cfg, t0, out bool changed1));
        Assert.True(changed1);
        Assert.True(track.HasBaseline);

        // 2. 5H 重置但未开启 5H 触发 -> 不触发
        var snap5hReset = new WarmupPoolSnapshot("gemini", true, 40, t0.AddHours(2), true, 100, t0.AddHours(5));
        Assert.Null(WarmupPolicyEvaluator.EvaluateQuotaResetTrigger(snap5hReset, track, cfg, t0.AddMinutes(5), out _));

        // 3. 周限额恢复满额且 resetTime 前移 -> 触发 WeeklyReset
        var snapWeeklyReset = new WarmupPoolSnapshot("gemini", true, 100, t0.AddDays(7), true, 100, t0.AddHours(5));
        var triggered = WarmupPolicyEvaluator.EvaluateQuotaResetTrigger(snapWeeklyReset, track, cfg, t0.AddHours(2).AddMinutes(5), out _);
        Assert.Equal(WarmupTriggerReason.WeeklyReset, triggered);

        // 4. 冷却期内即便再次跳变也不重复触发
        track.LastWarmupUtc = t0.AddHours(2).AddMinutes(5);
        var snapDuplicate = new WarmupPoolSnapshot("gemini", true, 100, t0.AddDays(14), true, 100, t0.AddHours(6));
        Assert.Null(WarmupPolicyEvaluator.EvaluateQuotaResetTrigger(snapDuplicate, track, cfg, t0.AddHours(2).AddMinutes(20), out _));
    }

    [Fact]
    public void PolicyEvaluator_IntervalJitterBoundsAndScheduleSlot()
    {
        var start = new DateTimeOffset(2027, 1, 2, 8, 0, 0, TimeSpan.Zero);
        var rng = new Random(123);
        for (int i = 0; i < 50; i++)
        {
            var next = WarmupPolicyEvaluator.ComputeNextIntervalRunUtc(start, 270, 10, rng);
            double mins = (next - start).TotalMinutes;
            Assert.InRange(mins, 270, 280);
        }

        var localNow = new DateTimeOffset(2027, 1, 2, 8, 35, 0, TimeSpan.FromHours(8));
        var slot = WarmupPolicyEvaluator.FindDueScheduleSlot(localNow, "08:30, 13:15", null, graceMinutes: 15);
        Assert.Equal("2027-01-02 08:30", slot);
        Assert.Null(WarmupPolicyEvaluator.FindDueScheduleSlot(localNow, "08:30, 13:15", slot, graceMinutes: 15));
        Assert.Null(WarmupPolicyEvaluator.FindDueScheduleSlot(localNow.AddMinutes(30), "08:30, 13:15", null, graceMinutes: 15));
    }

    [Fact]
    public void ParseModelIds_ExtractsValidIdsAndIgnoresHeaders()
    {
        string sample = """
            Available models:
            MODEL ID                  STATUS
            -----------------------   ------
            * gemini-4-carbon-low     ready
              gemini-4-neon-medium    ready
            • claude-sonnet-5-5       ready
            """;
        var ids = AntigravityCliWarmupProvider.ParseModelIds(sample);
        Assert.Equal(new[] { "gemini-4-carbon-low", "gemini-4-neon-medium", "claude-sonnet-5-5" }, ids);
    }

    [Fact]
    public async Task AntigravityProvider_IsolatesConsumerFileTokenAndCleansUpEvenOnFailure()
    {
        string fakeBinDir = Path.Combine(_tempDir, "fakebin");
        Directory.CreateDirectory(fakeBinDir);
        string fakeAgy = Path.Combine(fakeBinDir, "agy.exe");
        File.WriteAllText(fakeAgy, "");

        var config = new AppConfig();
        config.Proxy.Targets.CliPath = fakeAgy;

        var store = new AccountStore(_tempDir);
        var acc = store.Upsert("tester@example.com", "Tester", new TokenData
        {
            AccessToken = "ya29.fake-access-token",
            RefreshToken = "1//fake-refresh-token",
            ExpiresIn = 3600,
            ExpiryTimestamp = Account.NowSec() + 3600,
            OauthClientKey = OAuthClients.PersonalKey,
        });

        AgyCliInvocation? captured = null;
        string? observedTokenPath = null;
        string? observedTokenContent = null;

        var runner = new FakeAgyCliRunner(inv =>
        {
            captured = inv;
            string profileDir = inv.EnvironmentVariables["USERPROFILE"];
            observedTokenPath = Path.Combine(profileDir, ".gemini", "antigravity-cli", "antigravity-oauth-token");
            observedTokenContent = File.ReadAllText(observedTokenPath);
            // 模拟非零退出，验证 finally 仍可靠清理临时令牌文件
            return new AgyCliProcessOutput(1, "", "simulated failure", false, 123);
        });

        var provider = new AntigravityCliWarmupProvider(
            () => config,
            store,
            () => new QuotaRefresher(OutboundProxyOptions.SystemDefault),
            new AiToolSyncClient(),
            () => 27890,
            Path.Combine(_tempDir, "warmup-profiles"),
            runner);

        var candidate = WarmupAccountCandidate.FromLocalAccount(acc);
        var res = await provider.ExecuteWarmupAsync(candidate, "gemini-4-hydrogen-low", "1 + 2 = ?", 60);

        Assert.False(res.Success);
        Assert.NotNull(captured);
        Assert.Equal("1", captured!.EnvironmentVariables["AGY_CLI_FORCE_FILE_TOKEN_STORAGE"]);
        Assert.Equal("1", captured.EnvironmentVariables["AGY_CLI_DISABLE_AUTO_UPDATE"]);
        Assert.False(captured.EnvironmentVariables.ContainsKey("AGY_ADC_AUTH"));
        Assert.False(captured.EnvironmentVariables.ContainsKey("GOOGLE_APPLICATION_CREDENTIALS"));
        Assert.False(captured.EnvironmentVariables.ContainsKey("ANTIGRAVITY_PROJECT_ID"));
        Assert.Equal("http://127.0.0.1:27890", captured.EnvironmentVariables["HTTPS_PROXY"]);
        Assert.Contains("warmup-profiles", captured.EnvironmentVariables["USERPROFILE"]);
        Assert.Contains("--no-server", captured.Arguments);
        Assert.DoesNotContain("--mode", captured.Arguments);

        Assert.NotNull(observedTokenContent);
        using var doc = JsonDocument.Parse(observedTokenContent!);
        Assert.Equal("consumer", doc.RootElement.GetProperty("auth_method").GetString());
        var tokenObj = doc.RootElement.GetProperty("token");
        Assert.Equal("ya29.fake-access-token", tokenObj.GetProperty("access_token").GetString());
        Assert.Equal("1//fake-refresh-token", tokenObj.GetProperty("refresh_token").GetString());

        Assert.NotNull(observedTokenPath);
        Assert.False(File.Exists(observedTokenPath!), "Temporary antigravity-oauth-token must be deleted in finally even on CLI failure");
    }

    [Fact]
    public async Task AntigravityProvider_AiToolMode_AlwaysRequestsNonExclusiveLease_AndRefreshesStaleTokenWithoutProjectId()
    {
        string fakeBinDir = Path.Combine(_tempDir, "fakebin2");
        Directory.CreateDirectory(fakeBinDir);
        string fakeAgy = Path.Combine(fakeBinDir, "agy.exe");
        File.WriteAllText(fakeAgy, "");

        var leaseCalls = new List<(bool ExclusiveDesktop, bool ForceRefresh)>();
        var handler = new RecordingHttpMessageHandler(async req =>
        {
            string body = req.Content is null ? "" : await req.Content.ReadAsStringAsync();
            if (req.RequestUri!.AbsolutePath.EndsWith("/lease", StringComparison.Ordinal))
            {
                using var doc = JsonDocument.Parse(body);
                bool exclusive = doc.RootElement.GetProperty("exclusiveDesktop").GetBoolean();
                bool forceRefresh = doc.RootElement.GetProperty("forceRefresh").GetBoolean();
                leaseCalls.Add((exclusive, forceRefresh));

                string expiresAt = forceRefresh
                    ? DateTimeOffset.UtcNow.AddHours(1).ToString("O")
                    : DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O");
                string accessToken = forceRefresh ? "ya29.cloud-fresh" : "ya29.cloud-stale";
                string json = $$"""
                    {
                      "success": true,
                      "data": {
                        "id": "g-acc-1",
                        "displayName": "Cloud One",
                        "email": "cloud1@example.com",
                        "projectId": "",
                        "accessToken": "{{accessToken}}",
                        "refreshToken": "1//cloud-refresh",
                        "tokenExpiresAt": "{{expiresAt}}",
                        "proxyEnabled": true,
                        "proxyDisabledByLease": false
                      }
                    }
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var config = new AppConfig();
        config.Proxy.Targets.CliPath = fakeAgy;
        config.AiToolSync.Enabled = true;
        config.AiToolSync.BaseUrl = "https://aitool.example.test";
        config.AiToolSync.ProtectedSyncToken = SyncTokenProtector.Protect("atsync_key01.secretvalue123456");
        config.AiToolSync.ExclusiveDesktopGoogleLease = true; // 即便桌面切号开了独占，唤醒仍必须传 false

        string? seenAccessToken = null;
        var syncClient = new AiToolSyncClient(() => new HttpClient(handler));
        var runner = new FakeAgyCliRunner(inv =>
        {
            string tokenPath = Path.Combine(inv.EnvironmentVariables["USERPROFILE"], ".gemini", "antigravity-cli", "antigravity-oauth-token");
            using var doc = JsonDocument.Parse(File.ReadAllText(tokenPath));
            seenAccessToken = doc.RootElement.GetProperty("token").GetProperty("access_token").GetString();
            return new AgyCliProcessOutput(0, "7", "", false, 45);
        });
        var provider = new AntigravityCliWarmupProvider(
            () => config,
            new AccountStore(_tempDir),
            () => new QuotaRefresher(OutboundProxyOptions.SystemDefault),
            syncClient,
            () => null,
            Path.Combine(_tempDir, "warmup-profiles-cloud"),
            runner);

        var candidate = new WarmupAccountCandidate
        {
            Id = "g-acc-1",
            Provider = WarmupProviderKind.Antigravity,
            DisplayName = "Cloud One",
            Email = "cloud1@example.com",
            IsAiToolManaged = true,
            IsProxyActiveInAiTool = true,
            IsHealthy = true,
        };

        var res = await provider.ExecuteWarmupAsync(candidate, "gemini-4-hydrogen-low", "3 + 4 = ?", 60);
        Assert.True(res.Success);
        Assert.Equal("7", res.ResponsePreview);
        Assert.Equal(2, leaseCalls.Count);
        Assert.All(leaseCalls, c => Assert.False(c.ExclusiveDesktop));
        Assert.False(leaseCalls[0].ForceRefresh);
        Assert.True(leaseCalls[1].ForceRefresh);
        Assert.Equal("ya29.cloud-fresh", seenAccessToken);
    }

    [Fact]
    public async Task Scheduler_ExecutesSequentiallyPersistsStateAndSupportsSingleRun()
    {
        var config = new AppConfig();
        config.QuotaWarmup.Antigravity.Enabled = true;
        config.QuotaWarmup.Antigravity.AccountScope = AntigravityWarmupConfig.ScopeAll;
        config.QuotaWarmup.Antigravity.AccountStaggerSeconds = 0;

        var fakeProvider = new FakeWarmupProvider(new[]
        {
            new WarmupAccountCandidate { Id = "a1", Provider = WarmupProviderKind.Antigravity, DisplayName = "Acct1", Email = "a1@example.com", IsHealthy = true },
            new WarmupAccountCandidate { Id = "a2", Provider = WarmupProviderKind.Antigravity, DisplayName = "Acct2", Email = "a2@example.com", IsHealthy = true },
        });

        string statePath = Path.Combine(_tempDir, "warmup-state.json");
        using var scheduler = new QuotaWarmupScheduler(
            () => config,
            fakeProvider,
            statePath,
            startupGrace: TimeSpan.FromHours(1),
            tickInterval: TimeSpan.FromHours(1),
            promptGenerator: () => "2 + 3 = ?");

        var (exec, ok, fail) = await scheduler.RunRoundNowAsync();
        Assert.Equal(2, exec);
        Assert.Equal(2, ok);
        Assert.Equal(0, fail);
        Assert.Equal(new[] { "a1", "a2" }, fakeProvider.ExecutedIds);
        Assert.True(File.Exists(statePath));
        Assert.Equal(2, scheduler.GetHistorySnapshot().Count);

        var single = await scheduler.RunSingleAccountNowAsync("a1");
        Assert.True(single.Success);
        Assert.Equal(3, scheduler.GetHistorySnapshot().Count);

        scheduler.ClearHistory();
        Assert.Empty(scheduler.GetHistorySnapshot());
    }

    [Fact]
    public void Scheduler_OnConfigUpdated_RecalculatesShortenedIntervalAndClearsWhenDisabled()
    {
        var now = new DateTimeOffset(2027, 1, 2, 12, 0, 0, TimeSpan.Zero);
        var config = new AppConfig();
        config.QuotaWarmup.Antigravity.Enabled = true;
        config.QuotaWarmup.Antigravity.EnableIntervalPolling = true;
        config.QuotaWarmup.Antigravity.IntervalMinutes = 720;
        config.QuotaWarmup.Antigravity.JitterMinutes = 0;

        string statePath = Path.Combine(_tempDir, "warmup-state-recalc.json");
        using var scheduler = new QuotaWarmupScheduler(
            () => config,
            new FakeWarmupProvider(Array.Empty<WarmupAccountCandidate>()),
            statePath,
            startupGrace: TimeSpan.FromHours(1),
            tickInterval: TimeSpan.FromHours(1),
            nowUtc: () => now);

        scheduler.OnConfigUpdated(recalculateInterval: true);
        Assert.Equal(now.AddMinutes(720), scheduler.GetStatus().NextIntervalRunUtc);

        config.QuotaWarmup.Antigravity.IntervalMinutes = 270;
        config.QuotaWarmup.Antigravity.JitterMinutes = 10;
        scheduler.OnConfigUpdated(recalculateInterval: true);
        var next = scheduler.GetStatus().NextIntervalRunUtc;
        Assert.NotNull(next);
        Assert.InRange((next!.Value - now).TotalMinutes, 270, 280);

        config.QuotaWarmup.Antigravity.Enabled = false;
        scheduler.OnConfigUpdated(recalculateInterval: false);
        Assert.Null(scheduler.GetStatus().NextIntervalRunUtc);
    }

    [Fact]
    public async Task AntigravityProvider_UpstreamSocks5Mode_SetsHttpsProxyForGoCli()
    {
        string fakeBinDir = Path.Combine(_tempDir, "fakebin-socks");
        Directory.CreateDirectory(fakeBinDir);
        string fakeAgy = Path.Combine(fakeBinDir, "agy.exe");
        File.WriteAllText(fakeAgy, "");

        var config = new AppConfig();
        config.Proxy.Targets.CliPath = fakeAgy;
        config.Proxy.SetSelfProxyMode(SelfProxyModes.Upstream);
        config.Proxy.Upstream.Type = "socks5";
        config.Proxy.Upstream.Host = "127.0.0.1";
        config.Proxy.Upstream.Port = 10808;

        var store = new AccountStore(_tempDir);
        var acc = store.Upsert("socks-tester@example.com", "SocksTester", new TokenData
        {
            AccessToken = "ya29.fake-socks-token",
            RefreshToken = "1//fake-socks-refresh",
            ExpiresIn = 3600,
            ExpiryTimestamp = Account.NowSec() + 3600,
            ProjectId = "synthetic-socks-proj",
            OauthClientKey = OAuthClients.PersonalKey,
        });

        AgyCliInvocation? captured = null;
        var runner = new FakeAgyCliRunner(inv =>
        {
            captured = inv;
            return new AgyCliProcessOutput(0, "9", "", false, 35);
        });

        var provider = new AntigravityCliWarmupProvider(
            () => config,
            store,
            () => new QuotaRefresher(OutboundProxyOptions.SystemDefault),
            new AiToolSyncClient(),
            () => null,
            Path.Combine(_tempDir, "warmup-profiles-socks"),
            runner);

        var res = await provider.ExecuteWarmupAsync(WarmupAccountCandidate.FromLocalAccount(acc), "gemini-4-carbon-low", "4 + 5 = ?", 60);
        Assert.True(res.Success);
        Assert.NotNull(captured);
        Assert.Equal("socks5://127.0.0.1:10808", captured!.EnvironmentVariables["HTTPS_PROXY"]);
        Assert.Equal("socks5://127.0.0.1:10808", captured.EnvironmentVariables["HTTP_PROXY"]);
        Assert.Equal("socks5://127.0.0.1:10808", captured.EnvironmentVariables["ALL_PROXY"]);
    }

    private sealed class FakeAgyCliRunner(Func<AgyCliInvocation, AgyCliProcessOutput> handler) : IAgyCliRunner
    {
        public Task<AgyCliProcessOutput> RunAsync(AgyCliInvocation invocation, CancellationToken ct = default)
            => Task.FromResult(handler(invocation));
    }

    private sealed class RecordingHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => handler(request);
    }

    private sealed class FakeWarmupProvider(IReadOnlyList<WarmupAccountCandidate> candidates) : IWarmupProvider
    {
        public WarmupProviderKind Kind => WarmupProviderKind.Antigravity;
        public bool IsImplemented => true;
        public string DisplayName => "Fake";
        public List<string> ExecutedIds { get; } = new();

        public Task<IReadOnlyList<WarmupAccountCandidate>> ListCandidatesAsync(CancellationToken ct = default)
            => Task.FromResult(candidates);

        public Task<WarmupExecutionResult> ExecuteWarmupAsync(
            WarmupAccountCandidate candidate, string model, string prompt, int timeoutSeconds, CancellationToken ct = default)
        {
            ExecutedIds.Add(candidate.Id);
            return Task.FromResult(new WarmupExecutionResult(true, prompt, "5", 10, 0, null));
        }

        public Task<IReadOnlyList<string>> DiscoverModelsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(new[] { "gemini-4-carbon-low" });
    }
}
