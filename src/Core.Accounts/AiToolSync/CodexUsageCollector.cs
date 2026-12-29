using System.Globalization;
using System.Text;
using System.Text.Json;
using Core.Common.Io;
using Core.Common.Logging;
using Microsoft.Data.Sqlite;
using ZstdSharp;

namespace Core.Accounts.AiToolSync;

public sealed class CodexSyncCursorState
{
    /// <summary>已处理的 rollout 文件签名（相对路径 → "mtimeTicks:length:lastOrdinal"）。</summary>
    public Dictionary<string, string> RolloutStamps { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>已上传过的事件键（滚动保留最近 20000 条，叠加服务端 INSERT OR IGNORE 双重幂等）。</summary>
    public List<string> UploadedEventKeys { get; set; } = new();

    /// <summary>待重传的本地事件缓冲（AI-Tool 离线时落盘暂存，恢复后自动补传）。</summary>
    public List<SyncUsageEntryDto> PendingEntries { get; set; } = new();

    /// <summary>采集起点（仅上报不早于此 UTC 时刻的新事件，避免把历史走 custom 网关的老会话重复回传）。</summary>
    public DateTimeOffset CollectorWatermarkUtc { get; set; }
}

public sealed record CodexCollectionResult(int NewlyQueued, int TotalPending);

/// <summary>
/// 本地 Codex 调用日志增量采集器（零侵入，无需 MITM）：
/// 1. 扫描 ~/.codex/sessions 与 ~/.codex/archived_sessions 下近期修改的 .jsonl / .jsonl.zst；
/// 2. 跳过非官方 custom / magpie provider 的历史会话，只采集纯官方直连产生的 token_usage_record；
/// 3. 按 AI-Tool 三段口径换算（InputTokens = input_tokens - cached_input_tokens，避免缓存双计）；
/// 4. 只读查询 thread_history_1.sqlite 的失败 turn 记录，补全失败率统计；
/// 5. 结合 CodexLocalSwitchService 时间线归属到具体的 AI-Tool CodexAccount.Id & LinkedSiteId。
/// </summary>
public sealed class CodexUsageCollector
{
    private const int MaxRememberedEventKeys = 20000;
    private const int MaxPendingEntries = 5000;

    private static readonly JsonSerializerOptions CursorJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _codexHome;
    private readonly string _cursorPath;
    private readonly CodexLocalSwitchService _switcher;
    private readonly object _gate = new();
    private CodexSyncCursorState _state = new();
    private HashSet<string> _uploadedSet = new(StringComparer.Ordinal);

    public CodexUsageCollector(string dataDirectory, CodexLocalSwitchService switcher, string? codexHomeOverride = null)
    {
        _switcher = switcher;
        _codexHome = string.IsNullOrWhiteSpace(codexHomeOverride) ? switcher.CodexHome : codexHomeOverride;
        _cursorPath = Path.Combine(dataDirectory, "codex-usage-cursor.json");
        LoadState();
    }

    public int PendingCount
    {
        get { lock (_gate) return _state.PendingEntries.Count; }
    }

    /// <summary>扫描本地最新 Codex 会话与失败 turn，将未上报的新增事件放入待上传队列。</summary>
    public CodexCollectionResult CollectNewEvents()
    {
        lock (_gate)
        {
            var latestTimeline = _switcher.GetLatestTimelineEntry();
            // 尚未通过 AIToolManager 切过 Codex 账号时，不主动采集历史会话
            if (latestTimeline is null)
                return new CodexCollectionResult(0, _state.PendingEntries.Count);

            DateTimeOffset minTimestampUtc = _state.CollectorWatermarkUtc;
            bool dirty = false;
            if (minTimestampUtc == default)
            {
                minTimestampUtc = latestTimeline.SwitchedAtUtc.AddMinutes(-1);
                _state.CollectorWatermarkUtc = minTimestampUtc;
                dirty = true;
            }

            var pendingKeys = new HashSet<string>(_state.PendingEntries.Select(e => e.EventKey), StringComparer.Ordinal);
            int added = 0;

            foreach (string filePath in EnumerateRecentRolloutFiles(minTimestampUtc))
            {
                try
                {
                    var fi = new FileInfo(filePath);
                    if (!fi.Exists || fi.Length == 0) continue;

                    string relKey = Path.GetRelativePath(_codexHome, filePath);
                    string stamp = $"{fi.LastWriteTimeUtc.Ticks}:{fi.Length}";
                    if (_state.RolloutStamps.TryGetValue(relKey, out var prevStamp) && string.Equals(prevStamp, stamp, StringComparison.Ordinal))
                        continue;

                    var extracted = ParseRolloutFile(filePath, minTimestampUtc);
                    foreach (var entry in extracted)
                    {
                        if (_uploadedSet.Contains(entry.EventKey) || !pendingKeys.Add(entry.EventKey))
                            continue;
                        _state.PendingEntries.Add(entry);
                        added++;
                    }
                    _state.RolloutStamps[relKey] = stamp;
                    dirty = true;
                }
                catch (Exception ex)
                {
                    AppLog.Debug($"[codex-usage] 解析 rollout 文件跳过 ({Path.GetFileName(filePath)}): {ex.Message}");
                }
            }

            // 补充采集 thread_history_1.sqlite 中的失败 turn（用于失败率与错误日志展示）
            try
            {
                foreach (var failEntry in CollectFailedTurns(minTimestampUtc))
                {
                    if (_uploadedSet.Contains(failEntry.EventKey) || !pendingKeys.Add(failEntry.EventKey))
                        continue;
                    _state.PendingEntries.Add(failEntry);
                    added++;
                    dirty = true;
                }
            }
            catch (Exception ex)
            {
                AppLog.Debug($"[codex-usage] 读取失败 turn 跳过：{ex.Message}");
            }

            if (_state.PendingEntries.Count > MaxPendingEntries)
            {
                _state.PendingEntries.RemoveRange(0, _state.PendingEntries.Count - MaxPendingEntries);
                dirty = true;
            }

            if (dirty)
                SaveStateLocked();

            return new CodexCollectionResult(added, _state.PendingEntries.Count);
        }
    }

    /// <summary>取出最多 batchSize 条待上传事件（不立即移除，需待服务端确认后调用 AcknowledgeUploaded）。</summary>
    public List<SyncUsageEntryDto> PeekPendingBatch(int batchSize = 100)
    {
        lock (_gate)
        {
            return _state.PendingEntries.Take(Math.Clamp(batchSize, 1, 500)).ToList();
        }
    }

    /// <summary>确认一批事件已成功上传（或已被服务端去重），从待传队列移除并记入已上传集合。</summary>
    public void AcknowledgeUploaded(IEnumerable<string> eventKeys)
    {
        lock (_gate)
        {
            var done = new HashSet<string>(eventKeys, StringComparer.Ordinal);
            if (done.Count == 0) return;

            _state.PendingEntries.RemoveAll(e => done.Contains(e.EventKey));
            foreach (var k in done)
            {
                if (_uploadedSet.Add(k))
                    _state.UploadedEventKeys.Add(k);
            }
            if (_state.UploadedEventKeys.Count > MaxRememberedEventKeys)
            {
                int drop = _state.UploadedEventKeys.Count - MaxRememberedEventKeys;
                for (int i = 0; i < drop; i++)
                    _uploadedSet.Remove(_state.UploadedEventKeys[i]);
                _state.UploadedEventKeys.RemoveRange(0, drop);
            }
            SaveStateLocked();
        }
    }

    /// <summary>解析单个 Codex rollout 文件（支持 .jsonl 与 .jsonl.zst，流式逐行读取以降低大文件内存峰值）。</summary>
    internal List<SyncUsageEntryDto> ParseRolloutFile(string filePath, DateTimeOffset minTimestampUtc)
    {
        var results = new List<SyncUsageEntryDto>();
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using Stream stream = filePath.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)
            ? new DecompressionStream(fs)
            : fs;
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string? sessionId = null;
        string? modelProvider = null;
        string? workspaceAccountId = null;
        string currentModel = "codex";
        string currentEffort = "";
        var turnStartedAt = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var turnTtftMs = new Dictionary<string, int>(StringComparer.Ordinal);
        var turnDurationMs = new Dictionary<string, int>(StringComparer.Ordinal);
        var turnUsageIndices = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        string? line;
        int lineIdx = 0;
        while ((line = reader.ReadLine()) is not null)
        {
            lineIdx++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) continue;

                string type = GetString(root, "type") ?? "";
                if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
                    continue;

                if (type == "session_meta")
                {
                    sessionId = GetString(payload, "session_id") ?? GetString(payload, "id") ?? sessionId;
                    modelProvider = GetString(payload, "model_provider") ?? modelProvider;
                    workspaceAccountId = GetString(payload, "account_id") ?? GetString(payload, "creator_account_id") ?? workspaceAccountId;

                    // 跳过非官方自定义代理会话（避免把曾经走 AI-Tool 网关或 magpie 的记录重复回传）
                    if (IsNonOfficialProvider(modelProvider))
                        return new List<SyncUsageEntryDto>();
                }
                else if (type == "turn_context")
                {
                    if (GetString(payload, "model") is { Length: > 0 } m)
                        currentModel = m;
                    if (payload.TryGetProperty("collaboration_mode", out var cm) && cm.ValueKind == JsonValueKind.Object
                        && cm.TryGetProperty("settings", out var cs) && cs.ValueKind == JsonValueKind.Object)
                    {
                        if (GetString(cs, "model") is { Length: > 0 } cmModel)
                            currentModel = cmModel;
                        if (GetString(cs, "reasoning_effort") is { Length: > 0 } cmEffort)
                            currentEffort = cmEffort;
                    }
                    if (GetString(payload, "reasoning_effort") is { Length: > 0 } eff)
                        currentEffort = eff;
                    else if (GetString(payload, "effort") is { Length: > 0 } topEff)
                        currentEffort = topEff;
                }
                else if (type == "event_msg")
                {
                    string subType = GetString(payload, "type") ?? "";
                    if (subType == "task_started")
                    {
                        string? tid = GetString(payload, "turn_id");
                        if (!string.IsNullOrEmpty(tid) && TryParseTimestamp(GetString(root, "timestamp"), out var ts))
                            turnStartedAt[tid] = ts;
                    }
                    else if (subType == "task_complete")
                    {
                        string? tid = GetString(payload, "turn_id");
                        if (!string.IsNullOrEmpty(tid))
                        {
                            if (TryGetInt(payload, "time_to_first_token_ms", out int ttft))
                                turnTtftMs[tid] = ttft;
                            if (TryGetInt(payload, "duration_ms", out int dur))
                                turnDurationMs[tid] = dur;
                        }
                    }
                }
                else if (type == "token_usage_record")
                {
                    if (IsNonOfficialProvider(modelProvider))
                        return new List<SyncUsageEntryDto>();

                    if (!TryParseTimestamp(GetString(root, "timestamp"), out var eventTs))
                        continue;
                    if (eventTs < minTimestampUtc)
                        continue;

                    if (!payload.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                        continue;

                    int rawInput = GetInt(usage, "input_tokens");
                    int cachedInput = GetInt(usage, "cached_input_tokens");
                    int output = GetInt(usage, "output_tokens");
                    // AI-Tool 口径：InputTokens 为不含缓存的新输入，Total = Input + Cached + Output
                    int uncachedInput = Math.Max(0, rawInput - cachedInput);
                    int total = uncachedInput + cachedInput + output;
                    if (total <= 0) continue;

                    string turnId = GetString(payload, "turn_id") ?? "";
                    string threadId = GetString(payload, "thread_id") ?? GetString(payload, "session_id") ?? sessionId ?? "";
                    string responseId = GetString(payload, "response_id") ?? "";
                    int ordinal = GetInt(root, "ordinal");
                    string eventKey = !string.IsNullOrWhiteSpace(responseId)
                        ? $"resp:{responseId}"
                        : $"ord:{threadId}:{turnId}:{ordinal}:{lineIdx}";

                    var resolvedAccount = _switcher.ResolveAccountAt(eventTs, workspaceAccountId);
                    if (resolvedAccount is null || string.IsNullOrWhiteSpace(resolvedAccount.AiToolAccountId))
                        continue;

                    int estDurationMs = 0;
                    if (!string.IsNullOrEmpty(turnId) && turnStartedAt.TryGetValue(turnId, out var startTs))
                    {
                        double ms = (eventTs - startTs).TotalMilliseconds;
                        if (ms > 0 && ms < 3_600_000)
                            estDurationMs = (int)ms;
                    }

                    var entry = new SyncUsageEntryDto
                    {
                        EventKey = eventKey,
                        AccountId = resolvedAccount.AiToolAccountId,
                        LinkedSiteId = resolvedAccount.LinkedSiteId,
                        SessionId = threadId,
                        TurnId = turnId,
                        Model = currentModel,
                        Status = "success",
                        InputTokens = uncachedInput,
                        CachedTokens = cachedInput,
                        OutputTokens = output,
                        TotalTokens = total,
                        IsStreaming = true,
                        FirstTokenLatencyMs = 0,
                        TotalDurationMs = estDurationMs,
                        ReasoningEffort = currentEffort,
                        RequestedAt = eventTs.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                    };
                    results.Add(entry);
                    if (!string.IsNullOrEmpty(turnId))
                    {
                        if (!turnUsageIndices.TryGetValue(turnId, out var list))
                        {
                            list = new List<int>();
                            turnUsageIndices[turnId] = list;
                        }
                        list.Add(results.Count - 1);
                    }
                }
            }
            catch
            {
                // 单行畸形或半写入时跳过，等待下次增量采集
            }
        }

        // 用 task_complete 中的首字延迟补齐该 turn 首条请求
        foreach (var (tid, idxs) in turnUsageIndices)
        {
            if (idxs.Count == 0) continue;
            if (turnTtftMs.TryGetValue(tid, out int ttft) && ttft > 0)
                results[idxs[0]].FirstTokenLatencyMs = ttft;
            if (idxs.Count == 1 && turnDurationMs.TryGetValue(tid, out int dur) && dur > 0)
                results[idxs[0]].TotalDurationMs = dur;
        }

        return results;
    }

    private List<SyncUsageEntryDto> CollectFailedTurns(DateTimeOffset minTimestampUtc)
    {
        var outList = new List<SyncUsageEntryDto>();
        string historyDb = Path.Combine(_codexHome, "thread_history_1.sqlite");
        string stateDb = Path.Combine(_codexHome, "state_5.sqlite");
        if (!File.Exists(historyDb)) return outList;

        var threadMeta = LoadThreadMetadata(stateDb);
        long minUnix = minTimestampUtc.ToUnixTimeSeconds();

        var csb = new SqliteConnectionStringBuilder
        {
            DataSource = historyDb,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Shared,
        };
        using var conn = new SqliteConnection(csb.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT thread_id, turn_id, status, error_json, started_at, completed_at, duration_ms
            FROM thread_turns
            WHERE status IN ('failed', 'interrupted', 'canceled')
              AND COALESCE(completed_at, started_at, 0) >= $minTs
            ORDER BY COALESCE(completed_at, started_at, 0) DESC
            LIMIT 200";
        cmd.Parameters.AddWithValue("$minTs", minUnix);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            string threadId = reader.IsDBNull(0) ? "" : reader.GetString(0);
            string turnId = reader.IsDBNull(1) ? "" : reader.GetString(1);
            string rawStatus = reader.IsDBNull(2) ? "failed" : reader.GetString(2);
            string errJson = reader.IsDBNull(3) ? "" : reader.GetString(3);
            long startedAt = reader.IsDBNull(4) ? 0 : reader.GetInt64(4);
            long completedAt = reader.IsDBNull(5) ? startedAt : reader.GetInt64(5);
            int durationMs = reader.IsDBNull(6) ? 0 : (int)Math.Clamp(reader.GetInt64(6), 0, int.MaxValue);

            if (string.IsNullOrEmpty(threadId) || string.IsNullOrEmpty(turnId)) continue;

            threadMeta.TryGetValue(threadId, out var meta);
            if (IsNonOfficialProvider(meta.ModelProvider)) continue;

            var ts = DateTimeOffset.FromUnixTimeSeconds(completedAt > 0 ? completedAt : startedAt);
            if (ts < minTimestampUtc) continue;

            var acct = _switcher.ResolveAccountAt(ts, meta.CreatorAccountId);
            if (acct is null || string.IsNullOrWhiteSpace(acct.AiToolAccountId)) continue;

            var (msg, httpCode) = ParseCodexTurnError(errJson);
            string mappedStatus = rawStatus.Equals("interrupted", StringComparison.OrdinalIgnoreCase)
                || rawStatus.Equals("canceled", StringComparison.OrdinalIgnoreCase)
                    ? "canceled"
                    : "fail";

            outList.Add(new SyncUsageEntryDto
            {
                EventKey = $"turn-err:{threadId}:{turnId}",
                AccountId = acct.AiToolAccountId,
                LinkedSiteId = acct.LinkedSiteId,
                SessionId = threadId,
                TurnId = turnId,
                Model = string.IsNullOrWhiteSpace(meta.Model) ? "codex" : meta.Model!,
                Status = mappedStatus,
                ErrorMessage = msg,
                HttpStatusCode = httpCode,
                InputTokens = 0,
                CachedTokens = 0,
                OutputTokens = 0,
                TotalTokens = 0,
                IsStreaming = true,
                FirstTokenLatencyMs = 0,
                TotalDurationMs = durationMs,
                ReasoningEffort = meta.ReasoningEffort ?? "",
                RequestedAt = ts.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
            });
        }

        return outList;
    }

    private readonly record struct ThreadMeta(string? ModelProvider, string? Model, string? ReasoningEffort, string? CreatorAccountId);

    private static Dictionary<string, ThreadMeta> LoadThreadMetadata(string stateDbPath)
    {
        var map = new Dictionary<string, ThreadMeta>(StringComparer.Ordinal);
        if (!File.Exists(stateDbPath)) return map;
        try
        {
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = stateDbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Shared,
            };
            using var conn = new SqliteConnection(csb.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id, model_provider, model, reasoning_effort, creator_account_id FROM threads";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                if (r.IsDBNull(0)) continue;
                string id = r.GetString(0);
                map[id] = new ThreadMeta(
                    r.IsDBNull(1) ? null : r.GetString(1),
                    r.IsDBNull(2) ? null : r.GetString(2),
                    r.IsDBNull(3) ? null : r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4));
            }
        }
        catch { /* ignore */ }
        return map;
    }

    private IEnumerable<string> EnumerateRecentRolloutFiles(DateTimeOffset minTimestampUtc)
    {
        var dirs = new[]
        {
            Path.Combine(_codexHome, "sessions"),
            Path.Combine(_codexHome, "archived_sessions"),
        };
        DateTime cutoffUtc = minTimestampUtc.UtcDateTime.AddHours(-2);
        foreach (string dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "rollout-*", SearchOption.AllDirectories);
            }
            catch
            {
                continue;
            }
            foreach (string f in files)
            {
                if (!f.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                    && !f.EndsWith(".jsonl.zst", StringComparison.OrdinalIgnoreCase))
                    continue;
                DateTime mtime;
                try { mtime = File.GetLastWriteTimeUtc(f); } catch { continue; }
                if (mtime >= cutoffUtc)
                    yield return f;
            }
        }
    }

    private static bool IsNonOfficialProvider(string? provider)
    {
        if (string.IsNullOrWhiteSpace(provider)) return false;
        var p = provider.Trim();
        return !p.Equals("openai", StringComparison.OrdinalIgnoreCase)
            && !p.Equals("chatgpt", StringComparison.OrdinalIgnoreCase)
            && !p.Equals("codex", StringComparison.OrdinalIgnoreCase);
    }

    private static (string Message, int? HttpStatusCode) ParseCodexTurnError(string errorJson)
    {
        if (string.IsNullOrWhiteSpace(errorJson)) return ("Codex turn failed", null);
        try
        {
            using var doc = JsonDocument.Parse(errorJson);
            var root = doc.RootElement;
            string msg = GetString(root, "message") ?? errorJson;
            int? status = null;
            if (root.TryGetProperty("codexErrorInfo", out var info) && info.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in info.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object
                        && TryGetInt(prop.Value, "httpStatusCode", out int code) && code > 0)
                    {
                        status = code;
                        break;
                    }
                }
            }
            return (msg, status);
        }
        catch
        {
            return (errorJson, null);
        }
    }

    private static string? GetString(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static int GetInt(JsonElement obj, string prop)
        => TryGetInt(obj, prop, out int v) ? v : 0;

    private static bool TryGetInt(JsonElement obj, string prop, out int value)
    {
        value = 0;
        if (!obj.TryGetProperty(prop, out var el)) return false;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value)) return true;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out long l))
        {
            value = (int)Math.Clamp(l, int.MinValue, int.MaxValue);
            return true;
        }
        return false;
    }

    private static bool TryParseTimestamp(string? raw, out DateTimeOffset ts)
    {
        ts = default;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        return DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out ts);
    }

    private void LoadState()
    {
        lock (_gate)
        {
            _state = new CodexSyncCursorState();
            _uploadedSet = new HashSet<string>(StringComparer.Ordinal);
            if (!File.Exists(_cursorPath)) return;
            try
            {
                var loaded = JsonSerializer.Deserialize<CodexSyncCursorState>(File.ReadAllText(_cursorPath), CursorJson);
                if (loaded is not null)
                {
                    _state = loaded;
                    _state.RolloutStamps ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    _state.UploadedEventKeys ??= new List<string>();
                    _state.PendingEntries ??= new List<SyncUsageEntryDto>();
                    _uploadedSet = new HashSet<string>(_state.UploadedEventKeys, StringComparer.Ordinal);
                }
            }
            catch
            {
                // 静默忽略损坏的游标文件
            }
        }
    }

    private void SaveStateLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_cursorPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            AtomicFile.WriteText(_cursorPath, JsonSerializer.Serialize(_state, CursorJson));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[codex-usage] 保存采集游标失败：{ex.Message}");
        }
    }
}
