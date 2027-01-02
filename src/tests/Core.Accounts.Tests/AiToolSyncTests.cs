using System.Net;
using System.Text;
using System.Text.Json;
using Core.Accounts.AiToolSync;
using Core.Accounts.Models;
using Core.Accounts.Quota;
using Core.Accounts.Storage;
using Core.Accounts.Switching;
using Core.Common.Config;
using Core.Common.Discovery;
using Microsoft.Data.Sqlite;
using Xunit;
using ZstdSharp;

namespace Core.Accounts.Tests;

public sealed class AiToolSyncTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _codexHome;

    public AiToolSyncTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "agm-sync-test-" + Guid.NewGuid().ToString("N")[..8]);
        _codexHome = Path.Combine(_tempDir, ".codex");
        Directory.CreateDirectory(_codexHome);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* ignore */ }
    }

    [Fact]
    public void BaseUrlValidation_EnforcesHttpsForPublicHosts_AllowsHttpForPrivateLoopback()
    {
        Assert.Equal("https://aitool.example.com:5029/", AiToolSyncClient.ValidateBaseUrl("https://aitool.example.com:5029").ToString());
        Assert.Throws<AiToolSyncException>(() => AiToolSyncClient.ValidateBaseUrl("http://aitool.example.com:5029"));
        Assert.Throws<AiToolSyncException>(() => AiToolSyncClient.ValidateBaseUrl("ftp://aitool.example.com:5029"));
        Assert.Throws<AiToolSyncException>(() => AiToolSyncClient.ValidateBaseUrl(""));
        Assert.Equal("http://127.0.0.1:5029/", AiToolSyncClient.ValidateBaseUrl("http://127.0.0.1:5029").ToString());
        Assert.Equal("http://localhost:5029/", AiToolSyncClient.ValidateBaseUrl("http://localhost:5029").ToString());
        Assert.Equal("http://192.168.1.10:5029/", AiToolSyncClient.ValidateBaseUrl("http://192.168.1.10:5029").ToString());
        Assert.Equal("http://10.0.0.5:5029/", AiToolSyncClient.ValidateBaseUrl("http://10.0.0.5:5029").ToString());
        Assert.Equal("http://172.16.1.2:5029/", AiToolSyncClient.ValidateBaseUrl("http://172.16.1.2:5029").ToString());
    }

    [Fact]
    public void TokenProtector_RoundTripsWithDpapi_AndMasksSafely()
    {
        const string plain = "atsync_aabbccddeeff.SuperSecretValue1234567890";
        string protectedValue = SyncTokenProtector.Protect(plain);
        Assert.NotEqual(plain, protectedValue);
        Assert.DoesNotContain("SuperSecretValue", protectedValue);
        Assert.Equal(plain, SyncTokenProtector.Unprotect(protectedValue));

        // 升级平滑兼容：旧版 AntigravityManager 熵加密的 DPAPI 密文也能无损解密
        if (OperatingSystem.IsWindows())
        {
            byte[] legacyEntropy = Encoding.UTF8.GetBytes("AntigravityManager:AiToolSync:v1");
            byte[] legacyCipher = System.Security.Cryptography.ProtectedData.Protect(
                Encoding.UTF8.GetBytes(plain), legacyEntropy, System.Security.Cryptography.DataProtectionScope.CurrentUser);
            string legacyStored = "dpapi:" + Convert.ToBase64String(legacyCipher);
            Assert.Equal(plain, SyncTokenProtector.Unprotect(legacyStored));
        }

        string masked = SyncTokenProtector.Mask(plain);
        Assert.StartsWith("atsync_aab", masked);
        Assert.DoesNotContain("SuperSecretValue", masked);
        Assert.Null(SyncTokenProtector.Unprotect("not-valid-protected-data"));
    }

    [Fact]
    public void HmacSignature_IsDeterministicAndMatchesCanonicalSpecification()
    {
        const string token = "atsync_010203040506.testsecretvalue";
        byte[] body = Encoding.UTF8.GetBytes("""{"entries":[]}""");
        string sig1 = AiToolSyncClient.ComputeSignatureHex(token, "POST", "/sync/v1/codex/usage-logs", "1798500000", "nonce-1234567890", body);
        string sig2 = AiToolSyncClient.ComputeSignatureHex(token, "post", "/sync/v1/codex/usage-logs", "1798500000", "nonce-1234567890", body);
        string sigTampered = AiToolSyncClient.ComputeSignatureHex(token, "POST", "/sync/v1/codex/usage-logs", "1798500000", "nonce-1234567890", Encoding.UTF8.GetBytes("""{"entries":[1]}"""));

        Assert.Equal(64, sig1.Length);
        Assert.Equal("2ec302e1fad76165c14c1355954bac2590ff04950b54c5ea6a6ea58411697a28", sig1);
        Assert.Equal(sig1, sig2);
        Assert.NotEqual(sig1, sigTampered);
    }

    [Fact]
    public async Task SyncClient_AllEndpoints_SendValidHmacHeaders_AndHandleErrors()
    {
        const string token = "atsync_010203040506.testsecretvalue";
        const string baseUrl = "https://aitool.example.test:5029";
        var fixedNow = DateTimeOffset.FromUnixTimeSeconds(1798500000);
        var seenNonces = new HashSet<string>(StringComparer.Ordinal);
        var seenPaths = new List<string>();
        int requestCount = 0;

        using var handler = new StubHttpHandler(async (req, body) =>
        {
            requestCount++;
            Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
            Assert.Equal(token, req.Headers.Authorization?.Parameter);

            string ts = req.Headers.GetValues("X-Sync-Timestamp").Single();
            string nonce = req.Headers.GetValues("X-Sync-Nonce").Single();
            string sig = req.Headers.GetValues("X-Sync-Signature").Single();
            Assert.Equal("1798500000", ts);
            Assert.True(seenNonces.Add(nonce), "每次请求 Nonce 必须唯一");

            string pathAndQuery = req.RequestUri!.PathAndQuery;
            seenPaths.Add($"{req.Method.Method} {pathAndQuery}");
            string expectedSig = AiToolSyncClient.ComputeSignatureHex(token, req.Method.Method, pathAndQuery, ts, nonce, body);
            Assert.Equal(expectedSig, sig);

            await Task.CompletedTask;

            return (req.Method.Method, pathAndQuery) switch
            {
                ("GET", "/sync/v1/ping") => JsonResponse(HttpStatusCode.OK, """
                    {"success":true,"data":{"ok":true,"clientId":"cli-1","clientName":"Desktop Win","scopes":["codex:read","codex:lease","codex:report","codex:usage"],"serverTime":"2026-12-29T06:00:00Z"}}
                    """),
                ("GET", "/sync/v1/codex/accounts") => JsonResponse(HttpStatusCode.OK, """
                    {"success":true,"data":{"accounts":[{"id":"acct-1","displayName":"alice@example.com","email":"alice@example.com","accountId":"ws-1","planType":"plus","linkedSiteId":"site-1","isEnabled":true,"fiveHourUsedPercent":25.5,"weeklyUsedPercent":40.0}]}}
                    """),
                ("POST", "/sync/v1/codex/accounts/acct-1/lease") => JsonResponse(HttpStatusCode.OK, """
                    {"success":true,"data":{"id":"acct-1","displayName":"alice@example.com","email":"alice@example.com","accountId":"ws-1","linkedSiteId":"site-1","accessToken":"at-1","refreshToken":"rt-1","idToken":"id-1","refreshed":true}}
                    """),
                ("POST", "/sync/v1/codex/accounts/acct-1/refresh-quota") => JsonResponse(HttpStatusCode.OK, """
                    {"success":true,"data":{"accountId":"acct-1","planType":"plus","fiveHourUsedPercent":12.0,"weeklyUsedPercent":33.0,"windows":[{"id":"five-hour","label":"5H","usedPercent":12.0,"resetLabel":"3h 20m"}],"checkedAt":"2026-12-29T06:01:00Z"}}
                    """),
                ("POST", "/sync/v1/codex/accounts/acct-1/report-credential") => JsonResponse(HttpStatusCode.OK, """
                    {"success":true,"data":{"updated":true,"siteSynced":true}}
                    """),
                ("POST", "/sync/v1/codex/usage-logs") => JsonResponse(HttpStatusCode.OK, """
                    {"success":true,"data":{"inserted":2,"duplicates":1,"skipped":0}}
                    """),
                ("POST", "/sync/v1/codex/accounts/acct-conflict/report-credential") => JsonResponse(HttpStatusCode.Conflict, """
                    {"success":false,"errorCode":"credential_conflict","message":"server token is newer"}
                    """),
                ("POST", "/sync/v1/codex/accounts/acct-502/lease") => new HttpResponseMessage(HttpStatusCode.BadGateway)
                {
                    Content = new StringContent("<html>Bad Gateway</html>", Encoding.UTF8, "text/html"),
                },
                _ => JsonResponse(HttpStatusCode.NotFound, """{"success":false,"message":"not found"}"""),
            };
        });

        using var httpClient = new HttpClient(handler);
        var client = new AiToolSyncClient(() => httpClient, () => fixedNow);

        // 非法令牌必须在发请求前被拦截
        await Assert.ThrowsAsync<AiToolSyncException>(() => client.PingAsync(baseUrl, "atsync_missing_dot"));
        await Assert.ThrowsAsync<AiToolSyncException>(() => client.PingAsync(baseUrl, "badtoken.secret"));
        await Assert.ThrowsAsync<AiToolSyncException>(() => client.PingAsync("http://aitool.example.test:5029", token));
        Assert.Equal(0, requestCount);

        var ping = await client.PingAsync(baseUrl, token, "cli-1");
        Assert.True(ping.Ok);
        Assert.Equal("cli-1", ping.ClientId);
        Assert.Equal("Desktop Win", ping.ClientName);

        var accounts = await client.ListCodexAccountsAsync(baseUrl, token, "cli-1");
        Assert.Single(accounts);
        Assert.Equal("acct-1", accounts[0].Id);
        Assert.Equal(25.5, accounts[0].FiveHourUsedPercent);

        var lease = await client.LeaseCodexCredentialAsync(baseUrl, token, "cli-1", "acct-1", forceRefresh: true);
        Assert.Equal("at-1", lease.AccessToken);
        Assert.True(lease.Refreshed);

        var quota = await client.RefreshCodexQuotaAsync(baseUrl, token, "cli-1", "acct-1");
        Assert.Equal("acct-1", quota.AccountId);
        Assert.Equal(12.0, quota.FiveHourUsedPercent);
        Assert.Single(quota.Windows);

        var reported = await client.ReportCodexCredentialAsync(baseUrl, token, "cli-1", "acct-1", "rt-old", "at-new", "rt-new", "id-new", "2026-12-29T06:00:00Z");
        Assert.True(reported.Updated);
        Assert.True(reported.SiteSynced);

        var ingest = await client.UploadCodexUsageLogsAsync(baseUrl, token, "cli-1", new[]
        {
            new SyncUsageEntryDto { EventKey = "resp:1", AccountId = "acct-1", Model = "gpt-5.4", InputTokens = 10, OutputTokens = 5, TotalTokens = 15, RequestedAt = "2026-12-29T06:00:00Z" },
        });
        Assert.Equal(2, ingest.Inserted);
        Assert.Equal(1, ingest.Duplicates);

        // 409 JSON 错误应完整透传 StatusCode 和 ErrorCode
        var conflictEx = await Assert.ThrowsAsync<AiToolSyncException>(() =>
            client.ReportCodexCredentialAsync(baseUrl, token, "cli-1", "acct-conflict", "rt-stale", "at-x", "rt-x", "id-x", null));
        Assert.Equal(409, conflictEx.StatusCode);
        Assert.Equal("credential_conflict", conflictEx.ErrorCode);

        // 非 JSON 502 错误体应按 HTTP 状态码报错
        var gatewayEx = await Assert.ThrowsAsync<AiToolSyncException>(() =>
            client.LeaseCodexCredentialAsync(baseUrl, token, "cli-1", "acct-502"));
        Assert.Equal(502, gatewayEx.StatusCode);
        Assert.Contains("502", gatewayEx.Message);
    }

    [Fact]
    public async Task CodexLocalSwitchService_CleansCustomConfig_WritesAuthJson_AndTracksTimelineAcrossSwitches()
    {
        string configToml = """
            model = "gpt-6.1-terra"
            personality = "pragmatic"
            model_provider = "custom"
            model_catalog_json = 'C:\Users\demo\.codex\cc-switch-model-catalog.json'

            [model_providers.custom]
            name = "custom"
            base_url = "http://192.168.1.10:5029/v1"

            [model_providers.magpie]
            name = "magpie"
            base_url = "http://127.0.0.1:8888/v1"

            [mcp_servers.panel]
            url = "http://192.168.1.10:8033/mcp"
            """;
        File.WriteAllText(Path.Combine(_codexHome, "config.toml"), configToml);

        var switcher = new CodexLocalSwitchService(_tempDir, _codexHome);
        Assert.False(switcher.InspectConfigStatus().IsPureOfficial);

        var cfg = new AppConfig();
        var leaseA = new SyncCodexLeaseDto
        {
            Id = "11111111-1111-1111-1111-111111111111",
            LinkedSiteId = "22222222-2222-2222-2222-222222222222",
            DisplayName = "alice@example.com (plus)",
            Email = "alice@example.com",
            AccountId = "ws-001",
            AccessToken = "at-official-1",
            RefreshToken = "rt-official-1",
            IdToken = "id-official-1",
        };

        var result = await switcher.ApplyLeaseAsync(leaseA, cfg, ensureOfficialConfig: true, restartRunningDesktopIfNeeded: false);
        Assert.True(result.Success);
        Assert.True(result.ConfigCleaned);
        Assert.False(result.RelaunchedDesktop);
        Assert.True(switcher.InspectConfigStatus().IsPureOfficial);

        string cleanedToml = File.ReadAllText(switcher.ConfigTomlPath);
        Assert.DoesNotContain("model_provider", cleanedToml);
        Assert.DoesNotContain("model_providers.custom", cleanedToml);
        Assert.DoesNotContain("model_providers.magpie", cleanedToml);
        Assert.DoesNotContain("gpt-6.1-terra", cleanedToml);
        Assert.Contains("personality = \"pragmatic\"", cleanedToml);
        Assert.Contains("[mcp_servers.panel]", cleanedToml);

        var auth = switcher.ReadCurrentAuth();
        Assert.NotNull(auth);
        Assert.Equal("chatgpt", auth!.AuthMode);
        Assert.Equal("at-official-1", auth.Tokens!.AccessToken);
        Assert.Equal("rt-official-1", auth.Tokens.RefreshToken);
        Assert.Equal("ws-001", auth.Tokens.AccountId);

        // 时间线多账号交替归属验证（A @ T0 -> B @ T1 -> A @ T2）
        var t0 = new DateTimeOffset(2026, 12, 29, 1, 0, 0, TimeSpan.Zero);
        var t1 = new DateTimeOffset(2026, 12, 29, 2, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 12, 29, 3, 0, 0, TimeSpan.Zero);
        var timelineSwitcher = new CodexLocalSwitchService(Path.Combine(_tempDir, "tl"), _codexHome);
        timelineSwitcher.RecordTimelineEntry(new CodexTimelineEntry { SwitchedAtUtc = t0, AiToolAccountId = "acct-A", LinkedSiteId = "site-A", WorkspaceAccountId = "ws-A" });
        timelineSwitcher.RecordTimelineEntry(new CodexTimelineEntry { SwitchedAtUtc = t1, AiToolAccountId = "acct-B", LinkedSiteId = "site-B", WorkspaceAccountId = "ws-B" });
        timelineSwitcher.RecordTimelineEntry(new CodexTimelineEntry { SwitchedAtUtc = t2, AiToolAccountId = "acct-A", LinkedSiteId = "site-A", WorkspaceAccountId = "ws-A" });

        Assert.Equal("acct-A", timelineSwitcher.ResolveAccountAt(t0.AddMinutes(15), "ws-A")?.AiToolAccountId);
        Assert.Equal("acct-B", timelineSwitcher.ResolveAccountAt(t1.AddMinutes(15), "ws-B")?.AiToolAccountId);
        Assert.Equal("acct-A", timelineSwitcher.ResolveAccountAt(t2.AddMinutes(15), "ws-A")?.AiToolAccountId);
        // 切到 B 后继续在 A 创建的旧会话里对话：session_meta.creator_account_id 仍为 ws-A，必须按时间线归属到 B 而非错算回 A
        Assert.Equal("acct-B", timelineSwitcher.ResolveAccountAt(t1.AddMinutes(15), "ws-A")?.AiToolAccountId);
        // 切到 B 前 2 秒内 A 发出的最后一条请求（例如 429）不得被 B 误抢
        Assert.Equal("acct-A", timelineSwitcher.ResolveAccountAt(t1.AddSeconds(-2))?.AiToolAccountId);
    }

    [Fact]
    public void CodexUsageCollector_ParsesZstdRollout_ConvertsTokenSemantics_SkipsCustom_AndHandlesIdleAndTopLevelEffort()
    {
        var switcher = new CodexLocalSwitchService(_tempDir, _codexHome);
        var switchTime = new DateTimeOffset(2026, 12, 29, 4, 0, 0, TimeSpan.Zero);
        switcher.RecordTimelineEntry(new CodexTimelineEntry
        {
            SwitchedAtUtc = switchTime,
            AiToolAccountId = "11111111-1111-1111-1111-111111111111",
            LinkedSiteId = "22222222-2222-2222-2222-222222222222",
            Email = "alice@example.com",
            WorkspaceAccountId = "ws-001",
            LastKnownAccessToken = "at-1",
            LastKnownRefreshToken = "rt-1",
        });

        string sessDir = Path.Combine(_codexHome, "sessions", "2026", "12", "29");
        Directory.CreateDirectory(sessDir);

        // 1. Official zstd rollout with collaboration_mode + a second turn using top-level "effort"
        string officialJsonl = string.Join('\n', new[]
        {
            """{"timestamp":"2026-12-29T04:05:00.000Z","ordinal":0,"type":"session_meta","payload":{"session_id":"sess-official","model_provider":"openai","account_id":"ws-001"}}""",
            """{"timestamp":"2026-12-29T04:05:01.000Z","ordinal":1,"type":"turn_context","payload":{"turn_id":"turn-1","model":"gpt-5.4","collaboration_mode":{"settings":{"model":"gpt-5.4","reasoning_effort":"high"}}}}""",
            """{"timestamp":"2026-12-29T04:05:01.000Z","ordinal":2,"type":"event_msg","payload":{"type":"task_started","turn_id":"turn-1"}}""",
            """{"timestamp":"2026-12-29T04:05:06.500Z","ordinal":10,"type":"token_usage_record","payload":{"thread_id":"sess-official","turn_id":"turn-1","response_id":"resp_abc123","usage":{"input_tokens":27625,"cached_input_tokens":19328,"output_tokens":160,"total_tokens":27785}}}""",
            """{"timestamp":"2026-12-29T04:05:07.000Z","ordinal":12,"type":"event_msg","payload":{"type":"task_complete","turn_id":"turn-1","duration_ms":6000,"time_to_first_token_ms":1450}}""",
            """{"timestamp":"2026-12-29T04:06:00.000Z","ordinal":13,"type":"turn_context","payload":{"turn_id":"turn-2","model":"gpt-5.4-mini","effort":"xhigh"}}""",
            """{"timestamp":"2026-12-29T04:06:02.000Z","ordinal":14,"type":"token_usage_record","payload":{"thread_id":"sess-official","turn_id":"turn-2","response_id":"resp_effort2","usage":{"input_tokens":500,"cached_input_tokens":100,"output_tokens":50,"total_tokens":550}}}""",
        });
        string zstFile = Path.Combine(sessDir, "rollout-2026-12-29T12-05-00-sess-official.jsonl.zst");
        using (var comp = new Compressor())
        {
            File.WriteAllBytes(zstFile, comp.Wrap(Encoding.UTF8.GetBytes(officialJsonl)).ToArray());
        }

        // 2. Custom & magpie provider rollouts -> must be ignored immediately on session_meta
        string customJsonl = string.Join('\n', new[]
        {
            """{"timestamp":"2026-12-29T04:06:00.000Z","ordinal":0,"type":"session_meta","payload":{"session_id":"sess-custom","model_provider":"custom"}}""",
            """{"timestamp":"2026-12-29T04:06:05.000Z","ordinal":5,"type":"token_usage_record","payload":{"thread_id":"sess-custom","turn_id":"turn-c","response_id":"resp_custom_skip","usage":{"input_tokens":1000,"cached_input_tokens":0,"output_tokens":50,"total_tokens":1050}}}""",
        });
        File.WriteAllText(Path.Combine(sessDir, "rollout-2026-12-29T12-06-00-sess-custom.jsonl"), customJsonl);

        // 3. 205 failed turns in thread_history_1.sqlite -> DESC LIMIT 200 must capture the newest (#205)
        string stateDb = Path.Combine(_codexHome, "state_5.sqlite");
        using (var conn = new SqliteConnection($"Data Source={stateDb}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE threads (id TEXT PRIMARY KEY, model_provider TEXT, model TEXT, reasoning_effort TEXT, creator_account_id TEXT);
                INSERT INTO threads VALUES ('sess-official', 'openai', 'gpt-5.4', 'high', 'ws-001');
                """;
            cmd.ExecuteNonQuery();
        }
        string histDb = Path.Combine(_codexHome, "thread_history_1.sqlite");
        using (var conn = new SqliteConnection($"Data Source={histDb}"))
        {
            conn.Open();
            using var tx = conn.BeginTransaction();
            using (var create = conn.CreateCommand())
            {
                create.CommandText = "CREATE TABLE thread_turns (thread_id TEXT, turn_id TEXT, status TEXT, error_json TEXT, started_at INTEGER, completed_at INTEGER, duration_ms INTEGER);";
                create.ExecuteNonQuery();
            }
            long baseTs = new DateTimeOffset(2026, 12, 29, 4, 10, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            using var ins = conn.CreateCommand();
            ins.CommandText = "INSERT INTO thread_turns VALUES ('sess-official', $tid, 'failed', '{\"message\":\"rate limit\",\"codexErrorInfo\":{\"httpConnectionFailed\":{\"httpStatusCode\":429}}}', $s, $e, 2000);";
            var pTid = ins.Parameters.Add("$tid", SqliteType.Text);
            var pS = ins.Parameters.Add("$s", SqliteType.Integer);
            var pE = ins.Parameters.Add("$e", SqliteType.Integer);
            for (int i = 1; i <= 205; i++)
            {
                pTid.Value = $"turn-fail-{i:D3}";
                pS.Value = baseTs + i - 2;
                pE.Value = baseTs + i;
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }

        var collector = new CodexUsageCollector(_tempDir, switcher, _codexHome);
        var collected = collector.CollectNewEvents();
        Assert.Equal(202, collected.NewlyQueued); // 2 token_usage_records + 200 newest failed turns

        var batch = collector.PeekPendingBatch(250);
        var okEvent = batch.Single(e => e.EventKey == "resp:resp_abc123");
        Assert.Equal("11111111-1111-1111-1111-111111111111", okEvent.AccountId);
        Assert.Equal("22222222-2222-2222-2222-222222222222", okEvent.LinkedSiteId);
        Assert.Equal("gpt-5.4", okEvent.Model);
        Assert.Equal("high", okEvent.ReasoningEffort);
        Assert.Equal(8297, okEvent.InputTokens); // 27625 - 19328
        Assert.Equal(19328, okEvent.CachedTokens);
        Assert.Equal(160, okEvent.OutputTokens);
        Assert.Equal(27785, okEvent.TotalTokens);
        Assert.Equal(1450, okEvent.FirstTokenLatencyMs);
        Assert.Equal(6000, okEvent.TotalDurationMs);

        var topEffortEvent = batch.Single(e => e.EventKey == "resp:resp_effort2");
        Assert.Equal("gpt-5.4-mini", topEffortEvent.Model);
        Assert.Equal("xhigh", topEffortEvent.ReasoningEffort);
        Assert.Equal(400, topEffortEvent.InputTokens);

        Assert.Contains(batch, e => e.EventKey == "turn-err:sess-official:turn-fail-205" && e.Status == "fail" && e.HttpStatusCode == 429);
        Assert.DoesNotContain(batch, e => e.EventKey == "turn-err:sess-official:turn-fail-001");

        // Acknowledge all & verify cursor file is NOT rewritten on idle re-collect
        collector.AcknowledgeUploaded(batch.Select(e => e.EventKey));
        Assert.Equal(0, collector.PendingCount);

        string cursorPath = Path.Combine(_tempDir, "codex-usage-cursor.json");
        var sentinelTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(cursorPath, sentinelTime);

        var second = collector.CollectNewEvents();
        Assert.Equal(0, second.NewlyQueued);
        Assert.Equal(sentinelTime, File.GetLastWriteTimeUtc(cursorPath));
    }

    [Fact]
    public void CodexUsageCollector_ComputesPerRequestDurationAndTtft_InLongMultiStepAgentTurn_WithAndWithoutLogsSqlite()
    {
        var switcher = new CodexLocalSwitchService(_tempDir, _codexHome);
        var baseTime = new DateTimeOffset(2026, 12, 30, 8, 30, 0, TimeSpan.Zero);
        switcher.RecordTimelineEntry(new CodexTimelineEntry
        {
            SwitchedAtUtc = baseTime,
            AiToolAccountId = "11111111-1111-1111-1111-111111111111",
            LinkedSiteId = "22222222-2222-2222-2222-222222222222",
            Email = "alice@example.com",
            WorkspaceAccountId = "ws-001",
            LastKnownAccessToken = "at-1",
            LastKnownRefreshToken = "rt-1",
        });

        string sessDir = Path.Combine(_codexHome, "sessions", "2026", "12", "30");
        Directory.CreateDirectory(sessDir);

        // 模拟一条持续 48 分钟的多步 Agent turn（含工具执行、并行工具乱序完成、有/无 Reasoning 的纯 tool_call 请求）
        var t0 = new DateTimeOffset(2026, 12, 30, 8, 32, 45, 637, TimeSpan.Zero);
        var r1UserDone = t0.AddMilliseconds(33);                   // 08:32:45.670
        var r1ReasonStart = r1UserDone.AddMilliseconds(2093);      // TTFT = 2093ms
        var r1ReasonDone = r1ReasonStart.AddMilliseconds(741);
        var r1End = r1UserDone.AddMilliseconds(9451);              // Dur  = 9451ms

        // 46 分钟后的第 2 步请求（有并行工具乱序回写 + Reasoning started_at_ms）
        var r2ToolBComp = t0.AddMinutes(46).AddSeconds(30);        // 09:19:15.637（较晚完成）
        var r2ToolAComp = r2ToolBComp.AddMilliseconds(-400);       // 乱序更早完成，不应把起点拉回
        var r2TokenCnt = r2ToolBComp.AddMilliseconds(10);          // 09:19:15.647
        var r2ReasonStart = r2TokenCnt.AddMilliseconds(1376);      // TTFT = 1376ms
        var r2ReasonDone = r2ReasonStart.AddMilliseconds(900);
        var r2End = r2TokenCnt.AddMilliseconds(3782);              // Dur  = 3782ms（绝不能是 2793s！）

        // 48 分钟后的第 3 步请求（纯 custom_tool_call，rollout 无 Reasoning item_completed，依靠 logs_2.sqlite 补全首字与精确发包起点）
        var r3ToolDone = t0.AddMinutes(48).AddSeconds(2);          // 09:20:47.637
        var r3Dispatch = r3ToolDone.AddMilliseconds(20);           // logs_2.sqlite endpoint="/responses" 09:20:47.657
        var r3ItemAdded = r3Dispatch.AddMilliseconds(1850);        // logs_2.sqlite output_item.added TTFT = 1850ms
        var r3End = r3Dispatch.AddMilliseconds(6280);              // Dur = 6280ms（绝不能是 2888s！）

        static string Iso(DateTimeOffset dt) => dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

        string rolloutPath = Path.Combine(sessDir, "rollout-2026-12-30T16-32-45-thread-long.jsonl");
        string rollout = string.Join('\n', new[]
        {
            $$$"""{"timestamp":"{{{Iso(t0.AddSeconds(-5))}}}","type":"session_meta","payload":{"session_id":"thread-long","model_provider":"openai","account_id":"ws-001"}}""",
            $$$"""{"timestamp":"{{{Iso(t0)}}}","type":"event_msg","payload":{"type":"task_started","turn_id":"turn-long"}}""",
            $$$"""{"timestamp":"{{{Iso(t0.AddMilliseconds(20))}}}","type":"turn_context","payload":{"turn_id":"turn-long","model":"gpt-6.2-sol","effort":"high"}}""",
            $$$"""{"timestamp":"{{{Iso(r1UserDone)}}}","type":"event_msg","payload":{"type":"item_completed","turn_id":"turn-long","item":{"type":"UserMessage","id":"u1"},"started_at_ms":{{{r1UserDone.ToUnixTimeMilliseconds()}}},"completed_at_ms":{{{r1UserDone.ToUnixTimeMilliseconds()}}}}}""",
            $$$"""{"timestamp":"{{{Iso(r1ReasonDone)}}}","type":"event_msg","payload":{"type":"item_completed","turn_id":"turn-long","item":{"type":"Reasoning","id":"rs_1"},"started_at_ms":{{{r1ReasonStart.ToUnixTimeMilliseconds()}}},"completed_at_ms":{{{r1ReasonDone.ToUnixTimeMilliseconds()}}}}}""",
            $$$"""{"timestamp":"{{{Iso(r1End.AddMilliseconds(-5))}}}","type":"response_item","payload":{"type":"custom_tool_call","id":"ctc_1"}}""",
            $$$$"""{"timestamp":"{{{{Iso(r1End)}}}}","type":"token_usage_record","payload":{"thread_id":"thread-long","turn_id":"turn-long","response_id":"resp_step_1","model":"gpt-6.2-sol","usage":{"input_tokens":50000,"cached_input_tokens":45000,"output_tokens":200,"total_tokens":50200}}}""",

            $$$"""{"timestamp":"{{{Iso(r2ToolBComp)}}}","type":"event_msg","payload":{"type":"item_completed","turn_id":"turn-long","item":{"type":"McpToolCall","id":"m_b"},"started_at_ms":{{{r2ToolBComp.AddSeconds(-5).ToUnixTimeMilliseconds()}}},"completed_at_ms":{{{r2ToolBComp.ToUnixTimeMilliseconds()}}}}}""",
            $$$"""{"timestamp":"{{{Iso(r2ToolBComp.AddMilliseconds(5))}}}","type":"event_msg","payload":{"type":"item_completed","turn_id":"turn-long","item":{"type":"McpToolCall","id":"m_a"},"started_at_ms":{{{r2ToolAComp.AddSeconds(-5).ToUnixTimeMilliseconds()}}},"completed_at_ms":{{{r2ToolAComp.ToUnixTimeMilliseconds()}}}}}""",
            $$$"""{"timestamp":"{{{Iso(r2TokenCnt)}}}","type":"event_msg","payload":{"type":"token_count"}}""",
            $$$"""{"timestamp":"{{{Iso(r2ReasonDone)}}}","type":"event_msg","payload":{"type":"item_completed","turn_id":"turn-long","item":{"type":"Reasoning","id":"rs_2"},"started_at_ms":{{{r2ReasonStart.ToUnixTimeMilliseconds()}}},"completed_at_ms":{{{r2ReasonDone.ToUnixTimeMilliseconds()}}}}}""",
            $$$"""{"timestamp":"{{{Iso(r2End.AddMilliseconds(-5))}}}","type":"response_item","payload":{"type":"function_call","id":"fc_2"}}""",
            $$$$"""{"timestamp":"{{{{Iso(r2End)}}}}","type":"token_usage_record","payload":{"thread_id":"thread-long","turn_id":"turn-long","response_id":"resp_step_2","model":"gpt-6.2-sol","usage":{"input_tokens":75000,"cached_input_tokens":74000,"output_tokens":135,"total_tokens":75135}}}""",

            $$$"""{"timestamp":"{{{Iso(r3ToolDone)}}}","type":"response_item","payload":{"type":"function_call_output","id":"fco_2"}}""",
            $$$"""{"timestamp":"{{{Iso(r3End.AddMilliseconds(-15))}}}","type":"response_item","payload":{"type":"custom_tool_call","id":"ctc_3"}}""",
            $$$$"""{"timestamp":"{{{{Iso(r3End)}}}}","type":"token_usage_record","payload":{"thread_id":"thread-long","turn_id":"turn-long","response_id":"resp_step_3","model":"gpt-6.2-sol","usage":{"input_tokens":77259,"cached_input_tokens":76433,"output_tokens":236,"total_tokens":77495}}}""",
        });
        File.WriteAllText(rolloutPath, rollout);

        // 1. 先验证无 logs_2.sqlite 的纯 rollout 场景
        var collectorNoLog = new CodexUsageCollector(_tempDir, switcher, _codexHome);
        var entriesNoLog = collectorNoLog.ParseRolloutFile(rolloutPath, baseTime);
        Assert.Equal(3, entriesNoLog.Count);
        Assert.Equal(9451, entriesNoLog[0].TotalDurationMs);
        Assert.Equal(2093, entriesNoLog[0].FirstTokenLatencyMs);
        Assert.Equal(3782, entriesNoLog[1].TotalDurationMs);
        Assert.Equal(1376, entriesNoLog[1].FirstTokenLatencyMs);
        Assert.Equal(6300, entriesNoLog[2].TotalDurationMs); // 绝不是 2888s！
        Assert.Equal(0, entriesNoLog[2].FirstTokenLatencyMs); // 无 Reasoning 且无 logs_2.sqlite 时保持 0

        // 2. 写入 logs_2.sqlite（含 /responses 发包记录与 ctc_3 首个 output_item.added 记录）
        string logsDb = Path.Combine(_codexHome, "logs_2.sqlite");
        using (var conn = new SqliteConnection($"Data Source={logsDb}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE logs (id INTEGER PRIMARY KEY AUTOINCREMENT, ts INTEGER NOT NULL, ts_nanos INTEGER NOT NULL, level TEXT NOT NULL, target TEXT NOT NULL, feedback_log_body TEXT, thread_id TEXT);
                """;
            cmd.ExecuteNonQuery();

            void InsertLog(DateTimeOffset at, string target, string body)
            {
                using var ins = conn.CreateCommand();
                ins.CommandText = "INSERT INTO logs (ts, ts_nanos, level, target, feedback_log_body, thread_id) VALUES ($ts, $ns, 'INFO', $tgt, $body, 'thread-long')";
                long sec = at.ToUnixTimeSeconds();
                long ns = (at.Ticks - DateTimeOffset.FromUnixTimeSeconds(sec).Ticks) * 100;
                ins.Parameters.AddWithValue("$ts", sec);
                ins.Parameters.AddWithValue("$ns", ns);
                ins.Parameters.AddWithValue("$tgt", target);
                ins.Parameters.AddWithValue("$body", body);
                ins.ExecuteNonQuery();
            }

            InsertLog(r3Dispatch, "feedback_tags", "session_loop: endpoint=\"/responses\" auth_mode=\"Chatgpt\"");
            InsertLog(r3ItemAdded, "codex_core::stream_events_utils", "try_run_sampling_request: Output item item_type=\"custom_tool_call\" item_id=\"ctc_3\"");
            InsertLog(r3End.AddMilliseconds(-15), "codex_core::stream_events_utils", "handle_output_item_done: Output item item_type=\"custom_tool_call\" item_id=\"ctc_3\"");
        }

        var collectorWithLog = new CodexUsageCollector(_tempDir, switcher, _codexHome);
        var entriesWithLog = collectorWithLog.ParseRolloutFile(rolloutPath, baseTime);
        Assert.Equal(3, entriesWithLog.Count);
        Assert.Equal(6280, entriesWithLog[2].TotalDurationMs);
        Assert.Equal(1850, entriesWithLog[2].FirstTokenLatencyMs);
    }

    [Fact]
    public void CodexUsageCollector_FailedTurnOnCompactedSegmentThread_ResolvesExactTurnModel_AndNeverFabricatesCodex()
    {
        var switcher = new CodexLocalSwitchService(_tempDir, _codexHome);
        var baseTime = new DateTimeOffset(2026, 12, 30, 15, 0, 0, TimeSpan.Zero);
        switcher.RecordTimelineEntry(new CodexTimelineEntry
        {
            SwitchedAtUtc = baseTime,
            AiToolAccountId = "11111111-1111-1111-1111-111111111111",
            LinkedSiteId = "22222222-2222-2222-2222-222222222222",
            Email = "alice@example.com",
            WorkspaceAccountId = "ws-001",
            LastKnownAccessToken = "at-1",
            LastKnownRefreshToken = "rt-1",
        });

        // 复现真实线上场景：
        // 1. 会话发生压缩续写后 rollout 文件名为 rollout-...-<rootId>_<segmentId>.jsonl
        // 2. state_5.sqlite 的 threads.id 仍为 rootId，且 model 停留在最初的 gpt-6.2-sol
        // 3. 续写中途切到 gpt-6.3-astra (medium) 后被中断，thread_history_1.sqlite 记录的 thread_id 是 segmentId
        // 4. 另有一条彻底缺少模型的孤儿异常 turn，绝不能伪造 model="codex" 上报
        const string rootId = "01a2c1b3-0a39-7b31-93df-0cd640f32baf";
        const string segmentId = "01a2c784-a314-7b51-ba70-d568926cbf11";
        const string switchedTurnId = "01a2c78c-aa0d-73c1-b53c-ed4379b9d1d5";
        const string segmentFallbackTurnId = "01a2c78c-bbbb-73c1-b53c-ed4379b9d1d5";
        const string orphanThreadId = "01a2c999-0000-7000-8000-000000000000";

        string sessDir = Path.Combine(_codexHome, "sessions", "2026", "12", "30");
        Directory.CreateDirectory(sessDir);
        string rolloutPath = Path.Combine(sessDir, $"rollout-2026-12-30T23-14-48-{rootId}_{segmentId}.jsonl");
        File.WriteAllText(rolloutPath, string.Join('\n', new[]
        {
            $$$"""{"timestamp":"2026-12-30T15:14:48.000Z","type":"session_meta","payload":{"id":"{{{rootId}}}","session_id":"{{{rootId}}}","model_provider":"openai","account_id":"ws-001"}}""",
            $$$"""{"timestamp":"2026-12-30T15:15:00.000Z","type":"turn_context","payload":{"turn_id":"turn-initial","model":"gpt-6.2-sol","effort":"high"}}""",
            $$$"""{"timestamp":"2026-12-30T15:24:00.000Z","type":"turn_context","payload":{"turn_id":"{{{switchedTurnId}}}","model":"gpt-6.3-astra","effort":"medium"}}""",
            $$$$"""{"timestamp":"2026-12-30T15:24:10.000Z","type":"token_usage_record","payload":{"thread_id":"{{{{rootId}}}}","turn_id":"{{{{switchedTurnId}}}}","response_id":"resp_seg_ok","usage":{"input_tokens":1000,"cached_input_tokens":200,"output_tokens":50,"total_tokens":1050}}}""",
        }));

        string stateDb = Path.Combine(_codexHome, "state_5.sqlite");
        using (var conn = new SqliteConnection($"Data Source={stateDb}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                CREATE TABLE threads (id TEXT PRIMARY KEY, model_provider TEXT, model TEXT, reasoning_effort TEXT, creator_account_id TEXT, rollout_path TEXT);
                INSERT INTO threads VALUES ('{rootId}', 'openai', 'gpt-6.2-sol', 'high', 'ws-001', '{rolloutPath.Replace("'", "''")}');
                INSERT INTO threads VALUES ('{orphanThreadId}', 'openai', NULL, NULL, 'ws-001', '');
                """;
            cmd.ExecuteNonQuery();
        }

        string histDb = Path.Combine(_codexHome, "thread_history_1.sqlite");
        using (var conn = new SqliteConnection($"Data Source={histDb}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            long tErr1 = new DateTimeOffset(2026, 12, 30, 15, 45, 12, TimeSpan.Zero).ToUnixTimeSeconds();
            cmd.CommandText = $$"""
                CREATE TABLE thread_turns (thread_id TEXT, turn_id TEXT, status TEXT, error_json TEXT, started_at INTEGER, completed_at INTEGER, duration_ms INTEGER);
                INSERT INTO thread_turns VALUES ('{{segmentId}}', '{{switchedTurnId}}', 'interrupted', '', {{tErr1 - 30}}, {{tErr1}}, 30000);
                INSERT INTO thread_turns VALUES ('{{orphanThreadId}}', 'turn-orphan', 'failed', '{"message":"network error"}', {{tErr1 - 5}}, {{tErr1}}, 5000);
                """;
            cmd.ExecuteNonQuery();
        }

        var collector = new CodexUsageCollector(_tempDir, switcher, _codexHome);
        var first = collector.CollectNewEvents();
        Assert.Equal(2, first.NewlyQueued); // 1 token_usage_record + 1 interrupted turn（孤儿无模型 turn 被丢弃）

        var batch = collector.PeekPendingBatch(10);
        // 严禁出现任何 model == "codex" 的记录
        Assert.DoesNotContain(batch, e => e.Model.Equals("codex", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(batch, e => e.EventKey.Contains("turn-orphan", StringComparison.Ordinal));

        var errEvent = Assert.Single(batch, e => e.EventKey == $"turn-err:{segmentId}:{switchedTurnId}");
        Assert.Equal("gpt-6.3-astra", errEvent.Model);
        Assert.Equal("medium", errEvent.ReasoningEffort);
        Assert.Equal("canceled", errEvent.Status);

        collector.AcknowledgeUploaded(batch.Select(e => e.EventKey));

        // 第 2 轮采集：rollout 文件未修改（stamp 命中缓存跳过），此时新增一个基于 segmentId 的失败 turn，仍能按需扫描 rollout 或 state_5 解析出真实模型
        using (var conn = new SqliteConnection($"Data Source={histDb}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            long tErr2 = new DateTimeOffset(2026, 12, 30, 15, 46, 0, TimeSpan.Zero).ToUnixTimeSeconds();
            cmd.CommandText = $$"""
                INSERT INTO thread_turns VALUES ('{{segmentId}}', '{{segmentFallbackTurnId}}', 'failed', '{"message":"upstream timeout"}', {{tErr2 - 10}}, {{tErr2}}, 10000);
                """;
            cmd.ExecuteNonQuery();
        }

        var second = collector.CollectNewEvents();
        Assert.Equal(1, second.NewlyQueued);
        var batch2 = collector.PeekPendingBatch(10);
        var errEvent2 = Assert.Single(batch2);
        Assert.Equal($"turn-err:{segmentId}:{segmentFallbackTurnId}", errEvent2.EventKey);
        Assert.Equal("gpt-6.3-astra", errEvent2.Model);
        Assert.Equal("fail", errEvent2.Status);
    }

    [Fact]
    public void CodexUsageCollector_ContinuedThreadAfterAccountSwitch_AttributesToActiveAccountNotThreadCreator()
    {
        var switcher = new CodexLocalSwitchService(_tempDir, _codexHome);
        // 全部使用相对 UtcNow 的整秒时间戳，确保在任意宿主机/CI 日期下均通过 EnumerateRecentRolloutFiles 窗口
        var anchor = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var tPlus = anchor.AddHours(-10);
        var tCreated = tPlus.AddHours(5);
        var tPlusReq = tCreated.AddMinutes(45);
        var tTeam2 = tCreated.AddHours(1);
        var tTeam2Req = anchor.AddMinutes(-5);
        var tFailStart = tTeam2Req.AddSeconds(-8);
        var tFailEnd = tTeam2Req.AddSeconds(2);
        var tIntStart = tTeam2Req.AddSeconds(1);
        var tTeam1 = tFailEnd.AddSeconds(2);        // 仅在 Team2 429 失败 2 秒后切到同 Team 的 Team1
        var tIntEnd = tTeam1.AddSeconds(1);          // 切号重启打断了 Team2 发起的 turn
        var tTeam1Req = tTeam1.AddSeconds(90);

        static string Iso(DateTimeOffset dt) => dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

        // 1. 初始切到 PlusAccount，采集旧会话第一段（建立采集水位线在 tPlus - 1m）
        switcher.RecordTimelineEntry(new CodexTimelineEntry
        {
            SwitchedAtUtc = tPlus,
            AiToolAccountId = "acct-plus",
            LinkedSiteId = "site-plus",
            DisplayName = "PlusAccount",
            WorkspaceAccountId = "ws-plus-1111",
        });

        const string threadId = "01900000-0000-7000-8000-000000000001";
        string sessDir = Path.Combine(_codexHome, "sessions", "2027", "01", "01");
        Directory.CreateDirectory(sessDir);
        string rolloutPath = Path.Combine(sessDir, $"rollout-2027-01-01T15-08-16-{threadId}.jsonl");

        // 会话由 PlusAccount 创建（session_meta 仅首行记录 creator_account_id = ws-plus-1111，后续切号永不更新）
        var rolloutLines = new List<string>
        {
            $$$"""{"timestamp":"{{{Iso(tCreated)}}}","ordinal":0,"type":"session_meta","payload":{"session_id":"{{{threadId}}}","model_provider":"openai","creator_account_id":"ws-plus-1111"}}""",
            $$$"""{"timestamp":"{{{Iso(tCreated.AddSeconds(1))}}}","ordinal":1,"type":"turn_context","payload":{"turn_id":"turn-plus","model":"gpt-6.3-astra","effort":"high"}}""",
            $$$$"""{"timestamp":"{{{{Iso(tPlusReq)}}}}","ordinal":2,"type":"token_usage_record","payload":{"thread_id":"{{{{threadId}}}}","turn_id":"turn-plus","response_id":"resp_during_plus","model":"gpt-6.3-astra","usage":{"input_tokens":1000,"cached_input_tokens":200,"output_tokens":50,"total_tokens":1050}}}""",
        };
        File.WriteAllLines(rolloutPath, rolloutLines);

        // state_5.sqlite 的 creator_account_id 同样始终停留在创建者 ws-plus-1111
        string stateDb = Path.Combine(_codexHome, "state_5.sqlite");
        using (var conn = new SqliteConnection($"Data Source={stateDb}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"""
                CREATE TABLE threads (id TEXT PRIMARY KEY, model_provider TEXT, model TEXT, reasoning_effort TEXT, creator_account_id TEXT, rollout_path TEXT);
                INSERT INTO threads VALUES ('{threadId}', 'openai', 'gpt-6.3-astra', 'high', 'ws-plus-1111', '{rolloutPath.Replace("'", "''")}');
                """;
            cmd.ExecuteNonQuery();
        }

        var collector = new CodexUsageCollector(_tempDir, switcher, _codexHome);
        var r1 = collector.CollectNewEvents();
        Assert.Equal(1, r1.NewlyQueued);

        // 2. 切到 TeamAccount002，再切到共享同一 ws-team-shared 的 TeamAccount001
        switcher.RecordTimelineEntry(new CodexTimelineEntry
        {
            SwitchedAtUtc = tTeam2,
            AiToolAccountId = "acct-team2",
            LinkedSiteId = "site-team2",
            DisplayName = "TeamAccount002",
            WorkspaceAccountId = "ws-team-shared",
        });
        switcher.RecordTimelineEntry(new CodexTimelineEntry
        {
            SwitchedAtUtc = tTeam1,
            AiToolAccountId = "acct-team1",
            LinkedSiteId = "site-team1",
            DisplayName = "TeamAccount001",
            WorkspaceAccountId = "ws-team-shared",
        });

        // 在同一旧会话继续追加 TeamAccount002 与 TeamAccount001 期间的请求
        rolloutLines.Add($$$"""{"timestamp":"{{{Iso(tTeam2Req.AddSeconds(-7))}}}","ordinal":10,"type":"turn_context","payload":{"turn_id":"turn-team2","model":"gpt-6.3-astra","effort":"high"}}""");
        rolloutLines.Add($$$$"""{"timestamp":"{{{{Iso(tTeam2Req)}}}}","ordinal":11,"type":"token_usage_record","payload":{"thread_id":"{{{{threadId}}}}","turn_id":"turn-team2","response_id":"resp_during_team2","model":"gpt-6.3-astra","usage":{"input_tokens":138885,"cached_input_tokens":138624,"output_tokens":240,"total_tokens":139125}}}""");
        rolloutLines.Add($$$"""{"timestamp":"{{{Iso(tTeam1Req.AddSeconds(-12))}}}","ordinal":20,"type":"turn_context","payload":{"turn_id":"turn-team1","model":"gpt-6.3-astra","effort":"high"}}""");
        rolloutLines.Add($$$$"""{"timestamp":"{{{{Iso(tTeam1Req)}}}}","ordinal":21,"type":"token_usage_record","payload":{"thread_id":"{{{{threadId}}}}","turn_id":"turn-team1","response_id":"resp_during_team1","model":"gpt-6.3-astra","usage":{"input_tokens":5000,"cached_input_tokens":4000,"output_tokens":120,"total_tokens":5120}}}""");
        File.WriteAllLines(rolloutPath, rolloutLines);

        // thread_history_1.sqlite 记录：
        // 1) TeamAccount002 在切到 TeamAccount001 前 2 秒触发 429 失败；
        // 2) TeamAccount002 发起但在切号重启时被打断的 turn -> 应按发起时刻归属 TeamAccount002。
        string histDb = Path.Combine(_codexHome, "thread_history_1.sqlite");
        using (var conn = new SqliteConnection($"Data Source={histDb}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $$$$"""
                CREATE TABLE thread_turns (thread_id TEXT, turn_id TEXT, status TEXT, error_json TEXT, started_at INTEGER, completed_at INTEGER, duration_ms INTEGER);
                INSERT INTO thread_turns VALUES ('{{{{threadId}}}}', 'turn-team2-429', 'failed', '{"message":"usage limit reached","codexErrorInfo":{"usageLimitExceeded":{"httpStatusCode":429}}}', {{{{tFailStart.ToUnixTimeSeconds()}}}}, {{{{tFailEnd.ToUnixTimeSeconds()}}}}, 9900);
                INSERT INTO thread_turns VALUES ('{{{{threadId}}}}', 'turn-team2-interrupted', 'interrupted', '', {{{{tIntStart.ToUnixTimeSeconds()}}}}, {{{{tIntEnd.ToUnixTimeSeconds()}}}}, 4000);
                """;
            cmd.ExecuteNonQuery();
        }

        var r2 = collector.CollectNewEvents();
        Assert.Equal(4, r2.NewlyQueued);
        Assert.Equal(5, r2.TotalPending);

        var batch = collector.PeekPendingBatch(20);
        var plusEv = Assert.Single(batch, e => e.EventKey == "resp:resp_during_plus");
        Assert.Equal("acct-plus", plusEv.AccountId);
        Assert.Equal("site-plus", plusEv.LinkedSiteId);

        var team2Ev = Assert.Single(batch, e => e.EventKey == "resp:resp_during_team2");
        Assert.Equal("acct-team2", team2Ev.AccountId);
        Assert.Equal("site-team2", team2Ev.LinkedSiteId);

        var team2Fail = Assert.Single(batch, e => e.EventKey == $"turn-err:{threadId}:turn-team2-429");
        Assert.Equal("acct-team2", team2Fail.AccountId);
        Assert.Equal("site-team2", team2Fail.LinkedSiteId);

        var team2Int = Assert.Single(batch, e => e.EventKey == $"turn-err:{threadId}:turn-team2-interrupted");
        Assert.Equal("acct-team2", team2Int.AccountId);
        Assert.Equal("site-team2", team2Int.LinkedSiteId);

        var team1Ev = Assert.Single(batch, e => e.EventKey == "resp:resp_during_team1");
        Assert.Equal("acct-team1", team1Ev.AccountId);
        Assert.Equal("site-team1", team1Ev.LinkedSiteId);
    }

    [Fact]
    public async Task BackgroundWorker_ReportsLocalRotation_Heals409Conflict_AndIgnoresForeignWorkspace()
    {
        const string token = "atsync_key001.secretvalue999";
        const string baseUrl = "http://127.0.0.1:5029";

        var switcher = new CodexLocalSwitchService(_tempDir, _codexHome);
        var collector = new CodexUsageCollector(_tempDir, switcher, _codexHome);
        var cfg = new AppConfig
        {
            AiToolSync = new AiToolSyncConfig
            {
                Enabled = true,
                BaseUrl = baseUrl,
                ClientId = "cli-worker",
                ProtectedSyncToken = SyncTokenProtector.Protect(token),
                AutoReportCredentialRotation = true,
                AutoUploadCodexUsage = false,
            },
        };

        await switcher.ApplyLeaseAsync(new SyncCodexLeaseDto
        {
            Id = "acct-rot",
            LinkedSiteId = "site-rot",
            Email = "rot@example.com",
            AccountId = "ws-rot",
            AccessToken = "at-v1",
            RefreshToken = "rt-v1",
            IdToken = "id-v1",
        }, cfg, ensureOfficialConfig: false, restartRunningDesktopIfNeeded: false);

        var reportedPayloads = new List<string>();
        bool simulateConflict = false;
        int leaseCount = 0;

        using var handler = new StubHttpHandler(async (req, body) =>
        {
            await Task.CompletedTask;
            string bodyText = Encoding.UTF8.GetString(body);
            if (req.RequestUri!.AbsolutePath == "/sync/v1/codex/accounts/acct-rot/report-credential")
            {
                reportedPayloads.Add(bodyText);
                if (simulateConflict)
                {
                    return JsonResponse(HttpStatusCode.Conflict, """
                        {"success":false,"errorCode":"credential_conflict","message":"stale refresh token"}
                        """);
                }
                return JsonResponse(HttpStatusCode.OK, """{"success":true,"data":{"updated":true,"siteSynced":true}}""");
            }
            if (req.RequestUri.AbsolutePath == "/sync/v1/codex/accounts/acct-rot/lease")
            {
                leaseCount++;
                return JsonResponse(HttpStatusCode.OK, """
                    {"success":true,"data":{"id":"acct-rot","displayName":"rot@example.com","email":"rot@example.com","accountId":"ws-rot","linkedSiteId":"site-rot","accessToken":"at-server-v4","refreshToken":"rt-server-v4","idToken":"id-server-v4","refreshed":false}}
                    """);
            }
            return JsonResponse(HttpStatusCode.NotFound, """{"success":false,"message":"unexpected"}""");
        });

        using var httpClient = new HttpClient(handler);
        var syncClient = new AiToolSyncClient(() => httpClient);
        int configSaves = 0;
        using var worker = new CodexSyncBackgroundWorker(() => cfg, _ => configSaves++, syncClient, switcher, collector);

        // 1. 无变化时不回推
        var r0 = await worker.RunSyncOnceAsync();
        Assert.Null(r0.Error);
        Assert.Empty(reportedPayloads);

        // 2. 模拟本地 Codex 刷新了 token (v1 -> v2) -> 应携带 previousRefreshToken="rt-v1" 回推
        WriteAuthFile(switcher.AuthJsonPath, "ws-rot", "at-v2", "rt-v2", "id-v2");
        var r1 = await worker.RunSyncOnceAsync();
        Assert.Null(r1.Error);
        Assert.Single(reportedPayloads);
        Assert.Contains("\"previousRefreshToken\":\"rt-v1\"", reportedPayloads[0]);
        Assert.Contains("\"refreshToken\":\"rt-v2\"", reportedPayloads[0]);

        // 再次运行不应重复回推
        await worker.RunSyncOnceAsync();
        Assert.Single(reportedPayloads);

        // 3. 模拟本地又刷新 (v2 -> v3)，但服务端已抢先刷新返回 409 credential_conflict -> 应自动拉取服务端权威 v4 覆盖本地
        simulateConflict = true;
        WriteAuthFile(switcher.AuthJsonPath, "ws-rot", "at-v3", "rt-v3", "id-v3");
        var r2 = await worker.RunSyncOnceAsync();
        Assert.Null(r2.Error);
        Assert.Equal(2, reportedPayloads.Count);
        Assert.Equal(1, leaseCount);
        Assert.Equal(1, configSaves);
        var healedAuth = switcher.ReadCurrentAuth();
        Assert.Equal("at-server-v4", healedAuth?.Tokens?.AccessToken);
        Assert.Equal("rt-server-v4", healedAuth?.Tokens?.RefreshToken);

        // 4. 用户手动切到未托管的其他 workspace -> 严禁误回推
        simulateConflict = false;
        WriteAuthFile(switcher.AuthJsonPath, "ws-foreign-unmanaged", "at-foreign", "rt-foreign", "id-foreign");
        await worker.RunSyncOnceAsync();
        Assert.Equal(2, reportedPayloads.Count);
    }

    [Fact]
    public async Task BackgroundWorker_UsageBatching_RetainsOnOfflineFailure_AndRecoversAfterRestart()
    {
        const string token = "atsync_key002.secretvalue888";
        const string baseUrl = "http://127.0.0.1:5029";

        var switcher = new CodexLocalSwitchService(_tempDir, _codexHome);
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-5);
        switcher.RecordTimelineEntry(new CodexTimelineEntry
        {
            SwitchedAtUtc = baseTime,
            AiToolAccountId = "acct-batch",
            LinkedSiteId = "site-batch",
            Email = "batch@example.com",
            WorkspaceAccountId = "ws-batch",
            LastKnownAccessToken = "at-b",
            LastKnownRefreshToken = "rt-b",
        });

        // 写入 120 条官方 token_usage_record（跨 2 批：100 + 20）
        string sessDir = Path.Combine(_codexHome, "sessions", "2026", "12", "29");
        Directory.CreateDirectory(sessDir);
        var lines = new List<string>
        {
            JsonSerializer.Serialize(new
            {
                timestamp = baseTime.AddSeconds(1).ToString("O"),
                ordinal = 0,
                type = "session_meta",
                payload = new { session_id = "sess-b", model_provider = "openai", account_id = "ws-batch" },
            }),
            JsonSerializer.Serialize(new
            {
                timestamp = baseTime.AddSeconds(2).ToString("O"),
                ordinal = 1,
                type = "turn_context",
                payload = new { turn_id = "t-b", model = "gpt-5.4", effort = "medium" },
            }),
        };
        for (int i = 1; i <= 120; i++)
        {
            lines.Add(JsonSerializer.Serialize(new
            {
                timestamp = baseTime.AddSeconds(10 + i).ToString("O"),
                ordinal = i + 1,
                type = "token_usage_record",
                payload = new
                {
                    thread_id = "sess-b",
                    turn_id = "t-b",
                    response_id = $"resp_batch_{i:D3}",
                    usage = new { input_tokens = 1000, cached_input_tokens = 200, output_tokens = 50, total_tokens = 1050 },
                },
            }));
        }
        File.WriteAllLines(Path.Combine(sessDir, "rollout-batch.jsonl"), lines);

        var cfg = new AppConfig
        {
            AiToolSync = new AiToolSyncConfig
            {
                Enabled = true,
                BaseUrl = baseUrl,
                ProtectedSyncToken = SyncTokenProtector.Protect(token),
                AutoReportCredentialRotation = false,
                AutoUploadCodexUsage = true,
            },
        };

        bool serverOnline = false;
        var uploadedBatches = new List<int>();
        using var handler = new StubHttpHandler(async (req, body) =>
        {
            await Task.CompletedTask;
            if (!serverOnline)
                return JsonResponse(HttpStatusCode.ServiceUnavailable, """{"success":false,"message":"maintenance"}""");

            using var doc = JsonDocument.Parse(body);
            int count = doc.RootElement.GetProperty("entries").GetArrayLength();
            uploadedBatches.Add(count);
            return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new
            {
                success = true,
                data = new { inserted = count, duplicates = 0, skipped = 0 },
            }));
        });
        using var httpClient = new HttpClient(handler);
        var syncClient = new AiToolSyncClient(() => httpClient);

        // 1. 服务端离线 -> 120 条应暂存在待传队列并持久化落盘
        var collector1 = new CodexUsageCollector(_tempDir, switcher, _codexHome);
        using (var worker1 = new CodexSyncBackgroundWorker(() => cfg, null, syncClient, switcher, collector1))
        {
            var offlineRes = await worker1.RunSyncOnceAsync();
            Assert.NotNull(offlineRes.Error);
            Assert.Equal(0, offlineRes.Uploaded);
            Assert.Equal(120, offlineRes.Pending);
        }

        // 2. 模拟重启后从磁盘恢复待传队列，且服务端恢复在线 -> 应自动按 100 + 20 分批补传
        serverOnline = true;
        var collector2 = new CodexUsageCollector(_tempDir, switcher, _codexHome);
        Assert.Equal(120, collector2.PendingCount);
        using (var worker2 = new CodexSyncBackgroundWorker(() => cfg, null, syncClient, switcher, collector2))
        {
            var onlineRes = await worker2.RunSyncOnceAsync();
            Assert.Null(onlineRes.Error);
            Assert.Equal(120, onlineRes.Uploaded);
            Assert.Equal(0, onlineRes.Pending);
            Assert.Equal(new[] { 100, 20 }, uploadedBatches);
            Assert.Equal(120, worker2.GetStatus().TotalUploadedCount);

            // 再次运行零重复上传
            var repeatRes = await worker2.RunSyncOnceAsync();
            Assert.Equal(0, repeatRes.Uploaded);
            Assert.Equal(0, repeatRes.Pending);
            Assert.Equal(2, uploadedBatches.Count);
        }
    }

    [Fact]
    public async Task GoogleSync_PreservesLegacyFingerprint_SwitchesWithIsolatedFingerprint_AndUploadsUsageIdempotently()
    {
        const string token = "atsync_gkey001.googlesecretvalue123";
        const string baseUrl = "http://127.0.0.1:5029";

        var accountStore = new AccountStore(_tempDir);
        var serverFp = new DeviceProfile(
            "11112222-3333-4444-5555-666677778888",
            new string('a', 64),
            "aaaaaaaa-bbbb-4ccc-8ddd-eeeeeeeeeeee",
            "{ABCDEF12-3456-7890-ABCD-EF1234567890}");
        var differentLocalFp = new DeviceProfile(
            "99998888-7777-4666-8555-444433332222",
            new string('f', 64),
            "ffffffff-eeee-4ddd-8ccc-bbbbbbbbbbbb",
            "{FEDCBA98-7654-3210-FEDC-BA9876543210}");
        accountStore.Save(new Account
        {
            Email = "legacy@example.com",
            Name = "Legacy Account",
            DeviceProfile = differentLocalFp,
            Token = new TokenData { Email = "legacy@example.com", RefreshToken = "old-rt" },
        });

        bool bindProfileWasCalled = false;
        bool? sawExclusiveDesktop = null;
        var uploadedGoogleKeys = new List<string>();

        using var handler = new StubHttpHandler(async (req, body) =>
        {
            await Task.CompletedTask;
            string path = req.RequestUri!.AbsolutePath;
            string bodyText = Encoding.UTF8.GetString(body);
            if (req.Method == HttpMethod.Post && path.EndsWith("/bind-device-profile", StringComparison.Ordinal))
            {
                bindProfileWasCalled = true;
                return JsonResponse(HttpStatusCode.InternalServerError, """{"success":false,"message":"desktop must not overwrite server fingerprint"}""");
            }
            if (req.Method == HttpMethod.Post && path == "/sync/v1/google/accounts/g-legacy/lease")
            {
                using var doc = JsonDocument.Parse(bodyText);
                sawExclusiveDesktop = doc.RootElement.GetProperty("exclusiveDesktop").GetBoolean();
                return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new
                    {
                        id = "g-legacy",
                        displayName = "Legacy Account",
                        email = "legacy@example.com",
                        accountKind = "Antigravity",
                        projectId = "proj-legacy",
                        subscriptionTier = "pro",
                        linkedSiteId = "site-g-legacy",
                        accessToken = "gat-fresh-token",
                        refreshToken = "grt-fresh-token",
                        tokenExpiresAt = DateTimeOffset.UtcNow.AddMinutes(55).ToString("O"),
                        refreshed = true,
                        deviceProfile = new
                        {
                            machineId = serverFp.MachineId,
                            macMachineId = serverFp.MacMachineId,
                            devDeviceId = serverFp.DevDeviceId,
                            sqmId = serverFp.SqmId,
                        },
                        proxyEnabled = false,
                        proxyDisabledByLease = true,
                    },
                }));
            }
            if (req.Method == HttpMethod.Post && path == "/sync/v1/google/usage-logs")
            {
                using var doc = JsonDocument.Parse(bodyText);
                foreach (var el in doc.RootElement.GetProperty("entries").EnumerateArray())
                    uploadedGoogleKeys.Add(el.GetProperty("eventKey").GetString() ?? "");
                int n = doc.RootElement.GetProperty("entries").GetArrayLength();
                return JsonResponse(HttpStatusCode.OK, JsonSerializer.Serialize(new
                {
                    success = true,
                    data = new { inserted = n, duplicates = 0, skipped = 0 },
                }));
            }
            return JsonResponse(HttpStatusCode.NotFound, """{"success":false,"message":"not found"}""");
        });

        using var httpClient = new HttpClient(handler);
        var syncClient = new AiToolSyncClient(() => httpClient);
        var googleSwitcher = new GoogleAiToolSwitchService(_tempDir);
        var cfg = new AppConfig
        {
            AiToolSync = new AiToolSyncConfig
            {
                Enabled = true,
                BaseUrl = baseUrl,
                ProtectedSyncToken = SyncTokenProtector.Protect(token),
                AutoUploadCodexUsage = false,
                AutoReportCredentialRotation = false,
                AutoUploadGoogleUsage = true,
                ExclusiveDesktopGoogleLease = true,
            },
        };

        // 1. 申请桌面独占租约并执行安全切号：以 AI-Tool 服务端指纹为唯一权威，绝不反向覆盖服务端指纹，且严格遵循关进程→写指纹→写凭据→重启顺序
        var lease = await syncClient.LeaseGoogleCredentialAsync(baseUrl, token, null, "g-legacy", forceRefresh: false, exclusiveDesktop: true);
        Assert.False(bindProfileWasCalled);
        Assert.True(sawExclusiveDesktop);
        Assert.True(lease.ProxyDisabledByLease);
        Assert.False(lease.ProxyEnabled);

        var fakeEnv = new RecordingSwitchEnvironment();
        var switchService = new SwitchService(accountStore, cfg, new QuotaRefresher(), _tempDir, fakeEnv);
        var switchRes = await googleSwitcher.ApplyLeaseAsync(lease, accountStore, switchService, cfg);
        Assert.True(switchRes.Success, switchRes.Message);
        Assert.True(switchRes.ProxyDisabledByLease);
        Assert.Equal("11112222", switchRes.FingerprintShort);
        Assert.Equal(serverFp, fakeEnv.WrittenFingerprint);
        Assert.Equal(new[] { "close:classic", "fingerprint", "vscdb:classic", "launch:classic" }, fakeEnv.Order);

        // 3. 本机 Antigravity 请求日志通过后台守护器幂等回传至 /sync/v1/google/usage-logs
        var sampleTime = DateTimeOffset.UtcNow.AddSeconds(1);
        var codexSwitcher = new CodexLocalSwitchService(_tempDir, _codexHome);
        var codexCollector = new CodexUsageCollector(_tempDir, codexSwitcher, _codexHome);
        var googleCollector = new GoogleUsageCollector(_tempDir, googleSwitcher, _ => new[]
        {
            new LocalGoogleRequestSample(
                "agy:req-100", "conv-abc", "gemini-4-hydrogen", "success", "",
                1500, 4000, 320, 450, 2200, sampleTime),
        });
        using var worker = new CodexSyncBackgroundWorker(() => cfg, null, syncClient, codexSwitcher, codexCollector, googleCollector);
        var run1 = await worker.RunSyncOnceAsync();
        Assert.Null(run1.Error);
        Assert.Equal(1, run1.Uploaded);
        Assert.Equal(0, run1.Pending);
        Assert.Contains("agy:req-100", uploadedGoogleKeys);
        Assert.Equal(1, worker.GetStatus().GoogleTotalUploadedCount);

        // 二次同步零重复
        var run2 = await worker.RunSyncOnceAsync();
        Assert.Equal(0, run2.Uploaded);
        Assert.Single(uploadedGoogleKeys);
    }

    [Fact]
    public async Task BackgroundWorker_ManualSync_ForceRefreshesGoogleSamples_AndAggregatesBothErrors()
    {
        const string token = "atsync_agg001.secretvalue999";
        const string baseUrl = "http://127.0.0.1:5029";

        var codexSwitcher = new CodexLocalSwitchService(_tempDir, _codexHome);
        var googleSwitcher = new GoogleAiToolSwitchService(_tempDir);
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-2);

        codexSwitcher.RecordTimelineEntry(new CodexTimelineEntry
        {
            SwitchedAtUtc = t0,
            AiToolAccountId = "c-1",
            LinkedSiteId = "cs-1",
            Email = "c@example.com",
            WorkspaceAccountId = "ws-c1",
            LastKnownAccessToken = "at-c",
            LastKnownRefreshToken = "rt-c",
        });
        googleSwitcher.RecordTimelineEntry(new GoogleSyncTimelineEntry
        {
            SwitchedAtUtc = t0,
            AiToolAccountId = "g-1",
            LinkedSiteId = "gs-1",
            Email = "g@example.com",
            DeviceProfileFingerprint = "deadbeef",
        });

        string sessDir = Path.Combine(_codexHome, "sessions", "2026", "12", "29");
        Directory.CreateDirectory(sessDir);
        File.WriteAllLines(Path.Combine(sessDir, "rollout-err.jsonl"), new[]
        {
            JsonSerializer.Serialize(new { timestamp = t0.AddSeconds(1).ToString("O"), ordinal = 0, type = "session_meta", payload = new { session_id = "s-err", model_provider = "openai", account_id = "ws-c1" } }),
            JsonSerializer.Serialize(new { timestamp = t0.AddSeconds(5).ToString("O"), ordinal = 1, type = "token_usage_record", payload = new { thread_id = "s-err", turn_id = "t-err", response_id = "resp_err_1", model = "gpt-5.4", usage = new { input_tokens = 100, cached_input_tokens = 0, output_tokens = 20, total_tokens = 120 } } }),
        });

        bool? sawForceRefresh = null;
        var googleCollector = new GoogleUsageCollector(_tempDir, googleSwitcher, (_, force) =>
        {
            sawForceRefresh = force;
            return new[]
            {
                new LocalGoogleRequestSample("agy:err-1", "conv-e", "gemini-4-hydrogen", "success", "", 50, 10, 20, 100, 300, t0.AddSeconds(10)),
            };
        });
        var codexCollector = new CodexUsageCollector(_tempDir, codexSwitcher, _codexHome);

        using var handler = new StubHttpHandler(async (req, _) =>
        {
            await Task.CompletedTask;
            if (req.RequestUri!.AbsolutePath.Contains("/codex/"))
                return JsonResponse(HttpStatusCode.BadGateway, """{"success":false,"message":"codex down"}""");
            return JsonResponse(HttpStatusCode.Forbidden, """{"success":false,"message":"google scope missing","errorCode":"insufficient_scope"}""");
        });
        using var http = new HttpClient(handler);
        var client = new AiToolSyncClient(() => http);

        var cfg = new AppConfig
        {
            AiToolSync = new AiToolSyncConfig
            {
                Enabled = true,
                BaseUrl = baseUrl,
                ProtectedSyncToken = SyncTokenProtector.Protect(token),
                AutoReportCredentialRotation = false,
                AutoUploadCodexUsage = true,
                AutoUploadGoogleUsage = true,
            },
        };

        using var worker = new CodexSyncBackgroundWorker(() => cfg, null, client, codexSwitcher, codexCollector, googleCollector);
        var res = await worker.RunSyncOnceAsync(forceRefreshSources: true);
        Assert.True(sawForceRefresh);
        Assert.Equal(2, res.Pending);
        Assert.NotNull(res.Error);
        Assert.Contains("codex down", res.Error);
        Assert.Contains("google scope missing", res.Error);
    }

    [Fact]
    public async Task CodexLocalSwitchService_RespectsRestartFlag_NeverPopsHiddenTrayWindow_AndIsolatesOverrideHome()
    {
        static SyncCodexLeaseDto MakeLease(string suffix) => new()
        {
            Id = $"acct-desk-{suffix}",
            LinkedSiteId = $"site-desk-{suffix}",
            DisplayName = $"user-{suffix}@example.com",
            Email = $"user-{suffix}@example.com",
            AccountId = $"ws-{suffix}",
            AccessToken = $"at-{suffix}",
            RefreshToken = $"rt-{suffix}",
            IdToken = $"id-{suffix}",
        };

        void SeedCustomConfig() => File.WriteAllText(Path.Combine(_codexHome, "config.toml"), """
            model_provider = "custom"
            [model_providers.custom]
            base_url = "http://127.0.0.1:5029/v1"
            """);

        var cfg = new AppConfig();

        // 1. 即使 config.toml 被清理(cleaned=true) 且桌面端可见，restartRunningDesktopIfNeeded=false 绝不能强行重启或终止
        SeedCustomConfig();
        var visibleController = new RecordingCodexDesktopController(new CodexDesktopProcessState(true, true, @"C:\Mock\OpenAI.Codex\app\ChatGPT.exe"));
        var switcherNoRestart = new CodexLocalSwitchService(_tempDir, _codexHome, visibleController);
        var r1 = await switcherNoRestart.ApplyLeaseAsync(MakeLease("1"), cfg, ensureOfficialConfig: true, restartRunningDesktopIfNeeded: false);
        Assert.True(r1.Success);
        Assert.True(r1.ConfigCleaned);
        Assert.False(r1.RelaunchedDesktop);
        Assert.Equal(0, visibleController.RestartCalls);
        Assert.Equal(0, visibleController.StopBackgroundCalls);
        Assert.Contains("手动重启", r1.Message);

        // 2. Codex Desktop 仅驻留在系统托盘（主窗口已关闭、不可见）：即使允许自动重启，也绝不拉起弹窗，仅静默结束旧托盘会话
        SeedCustomConfig();
        var trayOnlyController = new RecordingCodexDesktopController(new CodexDesktopProcessState(true, false, @"C:\Mock\OpenAI.Codex\app\ChatGPT.exe"));
        var switcherTray = new CodexLocalSwitchService(_tempDir, _codexHome, trayOnlyController);
        var r2 = await switcherTray.ApplyLeaseAsync(MakeLease("2"), cfg, ensureOfficialConfig: true, restartRunningDesktopIfNeeded: true);
        Assert.True(r2.Success);
        Assert.False(r2.RelaunchedDesktop);
        Assert.Equal(0, trayOnlyController.RestartCalls);
        Assert.Equal(1, trayOnlyController.StopBackgroundCalls);
        Assert.Contains("未主动弹窗", r2.Message);

        // 3. Codex Desktop 确实有可见窗口且允许自动重启：正常重启生效
        var r3 = await switcherNoRestart.ApplyLeaseAsync(MakeLease("3"), cfg, ensureOfficialConfig: false, restartRunningDesktopIfNeeded: true);
        Assert.True(r3.Success);
        Assert.True(r3.RelaunchedDesktop);
        Assert.Equal(1, visibleController.RestartCalls);
        Assert.Equal(0, visibleController.StopBackgroundCalls);

        // 4. Codex Desktop 完全未运行时：绝不主动启动
        var notRunningController = new RecordingCodexDesktopController(new CodexDesktopProcessState(false, false, null));
        var switcherStopped = new CodexLocalSwitchService(_tempDir, _codexHome, notRunningController);
        var r4 = await switcherStopped.ApplyLeaseAsync(MakeLease("4"), cfg, ensureOfficialConfig: false, restartRunningDesktopIfNeeded: true);
        Assert.True(r4.Success);
        Assert.False(r4.RelaunchedDesktop);
        Assert.Equal(0, notRunningController.RestartCalls);
        Assert.Equal(0, notRunningController.StopBackgroundCalls);

        // 5. 传入 codexHomeOverride（测试隔离目录）且未显式注入 controller 时，默认使用 NoOpCodexDesktopController，绝不碰宿主机进程
        SeedCustomConfig();
        var isolatedSwitcher = new CodexLocalSwitchService(_tempDir, _codexHome);
        var r5 = await isolatedSwitcher.ApplyLeaseAsync(MakeLease("5"), cfg, ensureOfficialConfig: true, restartRunningDesktopIfNeeded: true);
        Assert.True(r5.Success);
        Assert.True(r5.ConfigCleaned);
        Assert.False(r5.RelaunchedDesktop);
    }

    [Fact]
    public async Task GoogleUsageCollector_PendingCount_IsLockFreeWhileCollectHoldsGate()
    {
        var googleSwitcher = new GoogleAiToolSwitchService(_tempDir);
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-2);
        googleSwitcher.RecordTimelineEntry(new GoogleSyncTimelineEntry
        {
            SwitchedAtUtc = t0,
            AiToolAccountId = "g-lockfree",
            LinkedSiteId = "gs-lockfree",
            Email = "lockfree@example.com",
            DeviceProfileFingerprint = "12345678",
        });

        using var scanEntered = new ManualResetEventSlim(false);
        using var allowScanFinish = new ManualResetEventSlim(false);
        var collector = new GoogleUsageCollector(_tempDir, googleSwitcher, (_, _) =>
        {
            scanEntered.Set();
            allowScanFinish.Wait(TimeSpan.FromSeconds(5));
            return new[]
            {
                new LocalGoogleRequestSample("agy:lf-1", "conv-lf", "gemini-4-hydrogen", "success", "", 100, 50, 20, 120, 400, t0.AddSeconds(5)),
            };
        });

        var collectTask = Task.Run(() => collector.CollectNewEvents(forceRefresh: true));
        try
        {
            Assert.True(scanEntered.Wait(TimeSpan.FromSeconds(3)), "采集扫描未进入");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            int pendingDuringScan = collector.PendingCount;
            sw.Stop();

            Assert.True(sw.ElapsedMilliseconds < 200, $"PendingCount 被后台扫描锁阻塞了 {sw.ElapsedMilliseconds} ms");
            Assert.Equal(0, pendingDuringScan);
            Assert.False(collectTask.IsCompleted);
        }
        finally
        {
            allowScanFinish.Set();
            await collectTask;
        }

        Assert.Equal(1, collector.PendingCount);

        // 重载磁盘后缓存计数仍与队列一致
        var reloaded = new GoogleUsageCollector(_tempDir, googleSwitcher, (_, _) => Array.Empty<LocalGoogleRequestSample>());
        Assert.Equal(1, reloaded.PendingCount);

        reloaded.AcknowledgeUploaded(new[] { "agy:lf-1" });
        Assert.Equal(0, reloaded.PendingCount);
    }

    private sealed class RecordingCodexDesktopController(CodexDesktopProcessState state) : ICodexDesktopController
    {
        public int InspectCalls { get; private set; }
        public int RestartCalls { get; private set; }
        public int StopBackgroundCalls { get; private set; }

        public CodexDesktopProcessState Inspect()
        {
            InspectCalls++;
            return state;
        }

        public Task<bool> RestartAsync(string? runningExe, AppConfig config, CancellationToken ct)
        {
            RestartCalls++;
            return Task.FromResult(true);
        }

        public Task<bool> StopBackgroundOnlyAsync(CancellationToken ct)
        {
            StopBackgroundCalls++;
            return Task.FromResult(true);
        }
    }

    private sealed class RecordingSwitchEnvironment : ISwitchEnvironment
    {
        public List<string> Order { get; } = new();
        public DeviceProfile? WrittenFingerprint { get; private set; }

        public InstalledClientsDiscovery DiscoverInstalled(AppConfig config) => new(
            Classic: new ClientTargetDiscovery(ClientDetectionStatus.AutoDetected, @"C:\Mock\Antigravity\Antigravity.exe", new[] { @"C:\Mock\Antigravity\Antigravity.exe" }, "mock"),
            Ide: new ClientTargetDiscovery(ClientDetectionStatus.NotFound, null, Array.Empty<string>(), "none"),
            Cli: new ClientTargetDiscovery(ClientDetectionStatus.NotFound, null, Array.Empty<string>(), "none"));

        public ProcessKiller.ClientStatus DetectRunning() => new(
            IdeRunning: false,
            ClassicRunning: true,
            IdeUserDataDir: null,
            IdeExePath: null,
            ClassicExePath: @"C:\Mock\Antigravity\Antigravity.exe");

        public bool FileExists(string? path) => !string.IsNullOrWhiteSpace(path);

        public Task<int> CloseClientAsync(bool ideTarget, CancellationToken ct = default)
        {
            Order.Add(ideTarget ? "close:ide" : "close:classic");
            return Task.FromResult(1);
        }

        public Task PostCloseSettleAsync(CancellationToken ct = default) => Task.CompletedTask;

        public bool LaunchClient(string? exePath)
        {
            Order.Add("launch:classic");
            return true;
        }

        public bool WriteKeyring(TokenData token) => true;

        public bool WriteVscDb(string? exePath, string? userDataDir, bool ideTarget, Account account, VscDbInjector injector)
        {
            Order.Add(ideTarget ? "vscdb:ide" : "vscdb:classic");
            return true;
        }

        public bool WriteFileCredentials(TokenData token, string keyringPayload) => true;
        public bool WriteAgyCli(TokenData token, string keyringPayload) => true;

        public void WriteDeviceFingerprint(DeviceFingerprintService fingerprints, DeviceProfile profile, VscDbInjector injector, string? exePath)
        {
            WrittenFingerprint = profile;
            Order.Add("fingerprint");
        }
    }

    private static void WriteAuthFile(string path, string workspaceId, string accessToken, string refreshToken, string idToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var doc = new CodexAuthDotJson
        {
            AuthMode = "chatgpt",
            Tokens = new CodexAuthTokens
            {
                AccountId = workspaceId,
                AccessToken = accessToken,
                RefreshToken = refreshToken,
                IdToken = idToken,
            },
            LastRefresh = DateTimeOffset.UtcNow.ToString("O"),
        };
        File.WriteAllText(path, JsonSerializer.Serialize(doc));
    }

    [Fact]
    public async Task AiToolSyncClient_MultiDeviceLease_DetectsOtherDevice_Parses409Conflict_AndSendsTakeoverFields()
    {
        const string localDev = "dev-local-1111";
        const string otherDev = "dev-other-2222";
        const string sharedClient = "client-same";

        // 即使复用同一 sync token（相同 ClientId），只要 DeviceId 不同就必须判定为他机占用
        var otherLease = new SyncActiveLeaseDto
        {
            ClientId = sharedClient,
            ClientName = "SyncToken-A",
            DeviceId = otherDev,
            DeviceName = "OFFICE-PC",
            RemoteIp = "203.0.113.9",
            LeasedAt = "2027-01-02T09:00:00Z",
        };
        Assert.True(AiToolSyncClient.IsLeaseHeldByOtherDevice(otherLease, localDev, sharedClient));
        Assert.False(AiToolSyncClient.IsLeaseHeldByCurrentDevice(otherLease, localDev, sharedClient));

        var selfLease = new SyncActiveLeaseDto
        {
            ClientId = sharedClient,
            DeviceId = localDev,
            DeviceName = "HOME-PC",
        };
        Assert.False(AiToolSyncClient.IsLeaseHeldByOtherDevice(selfLease, localDev, sharedClient));
        Assert.True(AiToolSyncClient.IsLeaseHeldByCurrentDevice(selfLease, localDev, sharedClient));

        // 若服务端未携带 DeviceId，则回退按 ClientId 判断
        var clientOnlyOther = new SyncActiveLeaseDto { ClientId = "client-other", ClientName = "Laptop" };
        Assert.True(AiToolSyncClient.IsLeaseHeldByOtherDevice(clientOnlyOther, localDev, sharedClient));
        Assert.False(AiToolSyncClient.IsLeaseHeldByOtherDevice(null, localDev, sharedClient));

        // 验证 409 lease_conflict 解析 ConflictHolder 与请求体携带 deviceId / deviceName / forceTakeover / leasePurpose
        var capturedBodies = new List<string>();
        bool firstCall = true;
        using var handler = new StubHttpHandler(async (req, body) =>
        {
            await Task.CompletedTask;
            capturedBodies.Add(Encoding.UTF8.GetString(body));
            if (req.RequestUri!.AbsolutePath == "/sync/v1/google/accounts/g-1/lease")
            {
                if (firstCall)
                {
                    firstCall = false;
                    return JsonResponse(HttpStatusCode.Conflict, """
                        {
                          "success": false,
                          "errorCode": "lease_conflict",
                          "message": "account leased by another device",
                          "data": {
                            "activeLease": {
                              "clientId": "client-same",
                              "deviceId": "dev-other-2222",
                              "deviceName": "OFFICE-PC",
                              "remoteIp": "203.0.113.9",
                              "leasedAt": "2027-01-02T09:00:00Z"
                            }
                          }
                        }
                        """);
                }
                return JsonResponse(HttpStatusCode.OK, """
                    {
                      "success": true,
                      "data": {
                        "id": "g-1",
                        "displayName": "AGY-1",
                        "email": "agy1@example.com",
                        "accessToken": "at-ok",
                        "refreshToken": "rt-ok",
                        "proxyEnabled": false,
                        "proxyDisabledByLease": true,
                        "activeLease": {
                          "clientId": "client-same",
                          "deviceId": "dev-local-1111",
                          "deviceName": "HOME-PC"
                        }
                      }
                    }
                    """);
            }
            return JsonResponse(HttpStatusCode.NotFound, """{"success":false,"message":"unexpected"}""");
        });

        using var http = new HttpClient(handler);
        var client = new AiToolSyncClient(() => http);

        var ex = await Assert.ThrowsAsync<AiToolSyncException>(() =>
            client.LeaseGoogleCredentialAsync(
                "http://127.0.0.1:5029", "atsync_key001.secret999", sharedClient, "g-1",
                exclusiveDesktop: true, deviceId: localDev, deviceName: "HOME-PC",
                forceTakeover: false, leasePurpose: "desktop"));

        Assert.Equal(409, ex.StatusCode);
        Assert.Equal("lease_conflict", ex.ErrorCode);
        Assert.NotNull(ex.ConflictHolder);
        Assert.Equal("OFFICE-PC", ex.ConflictHolder!.DeviceName);
        Assert.Contains("\"deviceId\":\"dev-local-1111\"", capturedBodies[0]);
        Assert.Contains("\"leasePurpose\":\"desktop\"", capturedBodies[0]);
        Assert.Contains("\"forceTakeover\":false", capturedBodies[0]);

        var okLease = await client.LeaseGoogleCredentialAsync(
            "http://127.0.0.1:5029", "atsync_key001.secret999", sharedClient, "g-1",
            exclusiveDesktop: true, deviceId: localDev, deviceName: "HOME-PC",
            forceTakeover: true, leasePurpose: "desktop");
        Assert.Equal(localDev, okLease.ActiveLease?.DeviceId);
        Assert.Contains("\"forceTakeover\":true", capturedBodies[1]);
    }

    [Fact]
    public void SyncGoogleAccountProjector_ReplacesStaleLocalQuotasWithLiveAiToolWindows()
    {
        var staleLocal = new Account
        {
            Id = "local-1",
            Email = "user3@example.com",
            Name = "Local Stale",
            SubscriptionTier = "PRO",
            Priority = 5,
            DeviceProfile = new DeviceProfile("m1", "mac1", "dev1", "sqm1"),
            QuotaGroups =
            [
                new QuotaGroup
                {
                    DisplayName = "Gemini Models",
                    Buckets =
                    [
                        new QuotaBucket { BucketId = "gemini-5h", Window = "5h", RemainingFraction = 0.01 },
                        new QuotaBucket { BucketId = "gemini-weekly", Window = "weekly", RemainingFraction = 0.53 },
                    ],
                },
            ],
        };

        var liveDto = new SyncGoogleAccountDto
        {
            Id = "cloud-3",
            Email = "user3@example.com",
            DisplayName = "GeminiPro3",
            SubscriptionTier = "pro",
            IsEnabled = false,
            LastQuotaCheckedAt = "2027-01-02T09:20:00Z",
            Windows =
            [
                new SyncQuotaWindowDto { Id = "gemini-5h", UsedPercent = 0, ResetAtUtc = "2027-01-02T12:51:00Z" },
                new SyncQuotaWindowDto { Id = "gemini-weekly", UsedPercent = 0, ResetAtUtc = "2027-01-06T03:29:00Z" },
                new SyncQuotaWindowDto { Id = "claude-gpt-oss", UsedPercent = 0, ResetAtUtc = "2027-01-02T12:51:00Z" },
            ],
        };

        var projected = SyncGoogleAccountProjector.ToAccount(liveDto, staleLocal, useDtoId: true);
        Assert.Equal("cloud-3", projected.Id);
        Assert.Equal("GeminiPro3", projected.Name);
        Assert.Equal("m1", projected.DeviceProfile?.MachineId);
        Assert.Equal(5, projected.Priority);

        var gemini = Assert.Single(projected.QuotaGroups, g => g.DisplayName == "Gemini Models");
        Assert.Equal(100, gemini.Buckets.Single(b => b.Window == "5h").Percentage);
        Assert.Equal(100, gemini.Buckets.Single(b => b.Window == "weekly").Percentage);
    }

    [Fact]
    public void AutoSwitchPolicyEvaluator_TriggersOnLowQuota_RespectsCooldown_ExcludesOtherDeviceAndProxyPool()
    {
        var now = DateTimeOffset.UtcNow;
        var cfg = new AutoSwitchConfig
        {
            Enabled = true,
            Gemini5hThresholdPct = 15,
            GeminiWeeklyThresholdPct = 10,
            MinTargetRemainingPct = 30,
            CooldownMinutes = 10,
            AllowTakeoverProxyPoolAccount = false,
        };

        // 未启用 / 冷却期内 / 无数据均不触发
        Assert.False(AutoSwitchPolicyEvaluator.EvaluateTrigger(5, 50, new AutoSwitchConfig { Enabled = false }, null, now).ShouldSwitch);
        Assert.False(AutoSwitchPolicyEvaluator.EvaluateTrigger(5, 50, cfg, now.AddMinutes(-3), now).ShouldSwitch);
        Assert.False(AutoSwitchPolicyEvaluator.EvaluateTrigger(-1, -1, cfg, null, now).ShouldSwitch);
        Assert.True(AutoSwitchPolicyEvaluator.EvaluateTrigger(15, 80, cfg, null, now).ShouldSwitch);
        Assert.True(AutoSwitchPolicyEvaluator.EvaluateTrigger(60, 10, cfg, null, now).ShouldSwitch);

        var candidates = new[]
        {
            new AutoSwitchCandidate("cur", "Current", "c@example.com", "PRO", true, false, false, true, 12, 70, 100),
            new AutoSwitchCandidate("other-pc", "OtherPC", "o@example.com", "ULTRA", true, false, IsLeasedByOtherDevice: true, true, 100, 100, 100),
            new AutoSwitchCandidate("proxy-on", "ProxyOn", "p@example.com", "PRO", true, IsProxyActiveInAiTool: true, false, true, 100, 100, 100),
            new AutoSwitchCandidate("low", "Low", "l@example.com", "PRO", true, false, false, true, 25, 90, 100),
            new AutoSwitchCandidate("safe-mid", "SafeMid", "m@example.com", "PRO", true, false, false, true, 62, 91, 100),
            new AutoSwitchCandidate("safe-top", "SafeTop", "t@example.com", "PRO", true, false, false, true, 100, 100, 100),
        };

        // 默认严禁选中他机占用账号 & 代理池活跃账号
        var ranked = AutoSwitchPolicyEvaluator.RankSafeCandidates("cur", candidates, 12, 70, cfg);
        Assert.Equal(new[] { "safe-top", "safe-mid" }, ranked.Select(x => x.Id).ToArray());

        // 即使允许接管代理池账号，也依然绝对禁止选中他机占用账号，且空闲账号仍排在代理池账号之前
        cfg.AllowTakeoverProxyPoolAccount = true;
        var rankedWithProxy = AutoSwitchPolicyEvaluator.RankSafeCandidates("cur", candidates, 12, 70, cfg);
        Assert.DoesNotContain(rankedWithProxy, x => x.Id == "other-pc");
        Assert.Equal("safe-top", rankedWithProxy[0].Id);
        Assert.Equal("proxy-on", rankedWithProxy[1].Id);
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode code, string json)
        => new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, byte[], Task<HttpResponseMessage>> _handler;

        public StubHttpHandler(Func<HttpRequestMessage, byte[], Task<HttpResponseMessage>> handler)
            => _handler = handler;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = request.Content is null
                ? Array.Empty<byte>()
                : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            return await _handler(request, body).ConfigureAwait(false);
        }
    }
}
