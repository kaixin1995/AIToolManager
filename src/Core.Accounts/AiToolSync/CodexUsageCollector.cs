using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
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
    private const int MaxSingleRequestDurationMsExact = 1_800_000;     // 有 logs_*.sqlite 精确发包时间时上限 30 分钟
    private const int MaxSingleRequestDurationMsExplicit = 900_000;    // 仅由 rollout 显式前置事件推算时上限 15 分钟
    private const int MaxSingleRequestDurationMsFallback = 300_000;    // 仅由上一条 token_usage_record 兜底时上限 5 分钟

    private static readonly Regex LogItemIdRegex = new(@"item_id=""([^""]+)""", RegexOptions.Compiled);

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
        var turnTtftMs = new Dictionary<string, int>(StringComparer.Ordinal);
        var turnDurationMs = new Dictionary<string, int>(StringComparer.Ordinal);
        var turnUsageIndices = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var exactLogEntryIndices = new HashSet<int>();

        // 单次 LLM 采样请求的精确时间窗口状态（杜绝把整轮多步 Agent turn 累计耗时算成单次请求用时）
        DateTimeOffset? stepStartAt = null;
        bool stepStartFromExplicitBoundary = false;
        DateTimeOffset? stepFirstOutputAt = null;
        bool hasModelOutputInStep = false;
        var stepOutputItemIds = new List<string>(4);
        LogsTimingIndex? logsTiming = null;
        bool logsTimingLoaded = false;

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
                bool hasLineTs = TryParseTimestamp(GetString(root, "timestamp"), out var lineTs);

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

                    if (hasLineTs)
                    {
                        stepStartAt = lineTs;
                        stepStartFromExplicitBoundary = true;
                        stepFirstOutputAt = null;
                        hasModelOutputInStep = false;
                        stepOutputItemIds.Clear();
                    }
                }
                else if (type == "event_msg")
                {
                    string subType = GetString(payload, "type") ?? "";
                    if (subType == "task_started")
                    {
                        if (hasLineTs)
                        {
                            stepStartAt = lineTs;
                            stepStartFromExplicitBoundary = true;
                            stepFirstOutputAt = null;
                            hasModelOutputInStep = false;
                            stepOutputItemIds.Clear();
                        }
                    }
                    else if (subType == "token_count")
                    {
                        if (hasLineTs && !hasModelOutputInStep)
                        {
                            if (stepStartAt is null || lineTs >= stepStartAt.Value)
                                stepStartAt = lineTs;
                            stepStartFromExplicitBoundary = true;
                        }
                    }
                    else if (subType == "item_completed")
                    {
                        string itemType = "";
                        string? itemId = null;
                        if (payload.TryGetProperty("item", out var itemEl) && itemEl.ValueKind == JsonValueKind.Object)
                        {
                            itemType = GetString(itemEl, "type") ?? "";
                            itemId = GetString(itemEl, "id");
                        }

                        if (IsModelOutputItemType(itemType))
                        {
                            hasModelOutputInStep = true;
                            if (TryGetLong(payload, "started_at_ms", out long startedAtMs) && startedAtMs > 0)
                            {
                                var sTs = DateTimeOffset.FromUnixTimeMilliseconds(startedAtMs);
                                if (stepFirstOutputAt is null || sTs < stepFirstOutputAt.Value)
                                    stepFirstOutputAt = sTs;
                            }
                            if (!string.IsNullOrEmpty(itemId))
                                stepOutputItemIds.Add(itemId);
                        }
                        else if (!hasModelOutputInStep)
                        {
                            // UserMessage / CommandExecution / McpToolCall / Extension 等非模型输出项完成，标志下一次 LLM 采样即将发起
                            DateTimeOffset? compTs = null;
                            if (TryGetLong(payload, "completed_at_ms", out long completedAtMs) && completedAtMs > 0)
                                compTs = DateTimeOffset.FromUnixTimeMilliseconds(completedAtMs);
                            else if (hasLineTs)
                                compTs = lineTs;

                            if (compTs is not null)
                            {
                                if (stepStartAt is null || compTs.Value >= stepStartAt.Value)
                                    stepStartAt = compTs;
                                stepStartFromExplicitBoundary = true;
                            }
                        }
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
                else if (type == "response_item")
                {
                    string itemType = GetString(payload, "type") ?? "";
                    string role = GetString(payload, "role") ?? "";
                    string? itemId = GetString(payload, "id");

                    if (IsPreRequestResponseItem(itemType, role))
                    {
                        if (hasLineTs && !hasModelOutputInStep)
                        {
                            if (stepStartAt is null || lineTs >= stepStartAt.Value)
                                stepStartAt = lineTs;
                            stepStartFromExplicitBoundary = true;
                        }
                    }
                    else if (IsModelOutputResponseItem(itemType, role))
                    {
                        hasModelOutputInStep = true;
                        if (!string.IsNullOrEmpty(itemId))
                            stepOutputItemIds.Add(itemId);
                    }
                }
                else if (type == "token_usage_record")
                {
                    if (IsNonOfficialProvider(modelProvider))
                        return new List<SyncUsageEntryDto>();

                    if (!hasLineTs)
                        continue;
                    var eventTs = lineTs;

                    if (eventTs < minTimestampUtc)
                    {
                        stepStartAt = eventTs;
                        stepStartFromExplicitBoundary = false;
                        stepFirstOutputAt = null;
                        hasModelOutputInStep = false;
                        stepOutputItemIds.Clear();
                        continue;
                    }

                    if (!payload.TryGetProperty("usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
                    {
                        stepStartAt = eventTs;
                        stepStartFromExplicitBoundary = false;
                        stepFirstOutputAt = null;
                        hasModelOutputInStep = false;
                        stepOutputItemIds.Clear();
                        continue;
                    }

                    int rawInput = GetInt(usage, "input_tokens");
                    int cachedInput = GetInt(usage, "cached_input_tokens");
                    int output = GetInt(usage, "output_tokens");
                    // AI-Tool 口径：InputTokens 为不含缓存的新输入，Total = Input + Cached + Output
                    int uncachedInput = Math.Max(0, rawInput - cachedInput);
                    int total = uncachedInput + cachedInput + output;

                    string turnId = GetString(payload, "turn_id") ?? "";
                    string threadId = GetString(payload, "thread_id") ?? GetString(payload, "session_id") ?? sessionId ?? "";
                    string responseId = GetString(payload, "response_id") ?? "";
                    string recordModel = GetString(payload, "model") is { Length: > 0 } pm ? pm : currentModel;

                    // 延迟加载当前会话在 logs_*.sqlite 中的毫秒级发包与首输出项时间戳（只读、约 2ms）
                    if (!logsTimingLoaded)
                    {
                        logsTimingLoaded = true;
                        if (!string.IsNullOrEmpty(threadId))
                            logsTiming = LoadLogsTimingIndex(threadId, minTimestampUtc.AddMinutes(-15));
                    }

                    if (total > 0)
                    {
                        int ordinal = GetInt(root, "ordinal");
                        string eventKey = !string.IsNullOrWhiteSpace(responseId)
                            ? $"resp:{responseId}"
                            : $"ord:{threadId}:{turnId}:{ordinal}:{lineIdx}";

                        var resolvedAccount = _switcher.ResolveAccountAt(eventTs, workspaceAccountId);
                        if (resolvedAccount is not null && !string.IsNullOrWhiteSpace(resolvedAccount.AiToolAccountId))
                        {
                            // 1. 综合 rollout item_completed(started_at_ms) 与 logs_*.sqlite(output_item.added) 取最早首输出时刻
                            DateTimeOffset? firstOutputAt = stepFirstOutputAt;
                            if (logsTiming is not null && stepOutputItemIds.Count > 0)
                            {
                                foreach (string iid in stepOutputItemIds)
                                {
                                    if (logsTiming.ItemAddedAt.TryGetValue(iid, out var tAdded)
                                        && tAdded <= eventTs
                                        && (firstOutputAt is null || tAdded < firstOutputAt.Value))
                                    {
                                        firstOutputAt = tAdded;
                                    }
                                }
                            }

                            // 2. 确定本次单步请求的发包起点（优先 logs_*.sqlite 精确 endpoint="/responses" 时间，其次 rollout 单步边界）
                            DateTimeOffset? reqStartAt = stepStartAt;
                            bool fromExactLog = false;
                            if (logsTiming is not null && logsTiming.RequestDispatchedAt.Count > 0)
                            {
                                var upperBound = firstOutputAt is { } fo && fo <= eventTs ? fo : eventTs;
                                var lowerBound = stepStartAt is { } ss ? ss.AddMilliseconds(-500) : eventTs.AddMinutes(-15);
                                var matchedDispatch = FindLatestInRange(logsTiming.RequestDispatchedAt, lowerBound, upperBound);
                                if (matchedDispatch is not null)
                                {
                                    reqStartAt = matchedDispatch;
                                    fromExactLog = true;
                                }
                            }

                            int maxAllowedMs = fromExactLog
                                ? MaxSingleRequestDurationMsExact
                                : (stepStartFromExplicitBoundary ? MaxSingleRequestDurationMsExplicit : MaxSingleRequestDurationMsFallback);

                            int estDurationMs = 0;
                            int estTtftMs = 0;
                            if (reqStartAt is { } start)
                            {
                                double durMs = (eventTs - start).TotalMilliseconds;
                                if (durMs > 0 && durMs <= maxAllowedMs)
                                    estDurationMs = (int)Math.Round(durMs);

                                if (firstOutputAt is { } firstOut)
                                {
                                    double ttftMs = (firstOut - start).TotalMilliseconds;
                                    if (ttftMs > 0 && (estDurationMs == 0 || ttftMs <= estDurationMs) && ttftMs <= maxAllowedMs)
                                        estTtftMs = (int)Math.Round(ttftMs);
                                }
                            }

                            var entry = new SyncUsageEntryDto
                            {
                                EventKey = eventKey,
                                AccountId = resolvedAccount.AiToolAccountId,
                                LinkedSiteId = resolvedAccount.LinkedSiteId,
                                SessionId = threadId,
                                TurnId = turnId,
                                Model = recordModel,
                                Status = "success",
                                InputTokens = uncachedInput,
                                CachedTokens = cachedInput,
                                OutputTokens = output,
                                TotalTokens = total,
                                IsStreaming = true,
                                FirstTokenLatencyMs = estTtftMs,
                                TotalDurationMs = estDurationMs,
                                ReasoningEffort = currentEffort,
                                RequestedAt = eventTs.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                            };
                            results.Add(entry);
                            int entryIdx = results.Count - 1;
                            if (fromExactLog)
                                exactLogEntryIndices.Add(entryIdx);
                            if (!string.IsNullOrEmpty(turnId))
                            {
                                if (!turnUsageIndices.TryGetValue(turnId, out var list))
                                {
                                    list = new List<int>();
                                    turnUsageIndices[turnId] = list;
                                }
                                list.Add(entryIdx);
                            }
                        }
                    }

                    // 当前请求结束，重置单步计时窗口（下一条工具输出或新 turn 会推进 stepStartAt）
                    stepStartAt = eventTs;
                    stepStartFromExplicitBoundary = false;
                    stepFirstOutputAt = null;
                    hasModelOutputInStep = false;
                    stepOutputItemIds.Clear();
                }
            }
            catch
            {
                // 单行畸形或半写入时跳过，等待下次增量采集
            }
        }

        // 兜底：若该 turn 首条请求尚未捕获首字/精确单步耗时，再用 task_complete 中的值补齐（绝不把整轮多步耗时套到多步 turn 上）
        foreach (var (tid, idxs) in turnUsageIndices)
        {
            if (idxs.Count == 0) continue;
            int firstIdx = idxs[0];
            var first = results[firstIdx];
            if (idxs.Count == 1
                && !exactLogEntryIndices.Contains(firstIdx)
                && turnDurationMs.TryGetValue(tid, out int dur) && dur > 0 && dur <= MaxSingleRequestDurationMsExplicit)
            {
                first.TotalDurationMs = dur;
            }
            if (first.FirstTokenLatencyMs == 0
                && turnTtftMs.TryGetValue(tid, out int ttft) && ttft > 0
                && (first.TotalDurationMs == 0 || ttft <= first.TotalDurationMs))
            {
                first.FirstTokenLatencyMs = ttft;
            }
        }

        return results;
    }

    private sealed class LogsTimingIndex
    {
        public List<DateTimeOffset> RequestDispatchedAt { get; } = new();
        public Dictionary<string, DateTimeOffset> ItemAddedAt { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// 只读查询 Codex logs_*.sqlite（按 idx_logs_thread_id_ts 索引查询，耗时通常 1-3ms）：
    /// 提取单步 /responses 精确发包时刻与首个 Output item 到达时刻（覆盖无 Reasoning 的纯 tool_call 请求）。
    /// </summary>
    private LogsTimingIndex? LoadLogsTimingIndex(string threadId, DateTimeOffset minTimestampUtc)
    {
        string? logsDb = FindLatestLogsDatabase(_codexHome);
        if (logsDb is null) return null;

        try
        {
            var index = new LogsTimingIndex();
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = logsDb,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Shared,
                DefaultTimeout = 2,
            };
            using var conn = new SqliteConnection(csb.ToString());
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT ts, ts_nanos, target, feedback_log_body
                FROM logs
                WHERE thread_id = $tid
                  AND ts >= $minTs
                  AND target IN ('codex_core::stream_events_utils', 'feedback_tags')
                ORDER BY ts ASC, ts_nanos ASC";
            cmd.Parameters.AddWithValue("$tid", threadId);
            cmd.Parameters.AddWithValue("$minTs", Math.Max(0, minTimestampUtc.ToUnixTimeSeconds()));

            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                long tsSec = r.GetInt64(0);
                long tsNanos = r.IsDBNull(1) ? 0 : r.GetInt64(1);
                string target = r.IsDBNull(2) ? "" : r.GetString(2);
                string body = r.IsDBNull(3) ? "" : r.GetString(3);

                var at = DateTimeOffset.FromUnixTimeSeconds(tsSec).AddTicks(tsNanos / 100);
                if (target == "feedback_tags")
                {
                    if (body.Contains("endpoint=\"/responses\"", StringComparison.Ordinal)
                        || body.Contains("/codex/responses\"", StringComparison.Ordinal))
                    {
                        index.RequestDispatchedAt.Add(at);
                    }
                }
                else if (target == "codex_core::stream_events_utils")
                {
                    if (!body.Contains("handle_output_item_done", StringComparison.Ordinal)
                        && body.Contains("Output item item_type=", StringComparison.Ordinal))
                    {
                        var m = LogItemIdRegex.Match(body);
                        if (m.Success)
                        {
                            string itemId = m.Groups[1].Value;
                            if (!index.ItemAddedAt.ContainsKey(itemId))
                                index.ItemAddedAt[itemId] = at;
                        }
                    }
                }
            }
            return index;
        }
        catch (Exception ex)
        {
            AppLog.Debug($"[codex-usage] 读取 logs_*.sqlite 耗时辅助索引跳过：{ex.Message}");
            return null;
        }
    }

    private static string? FindLatestLogsDatabase(string codexHome)
    {
        try
        {
            if (!Directory.Exists(codexHome)) return null;
            string? best = null;
            DateTime bestWrite = DateTime.MinValue;
            foreach (string path in Directory.EnumerateFiles(codexHome, "logs_*.sqlite", SearchOption.TopDirectoryOnly))
            {
                DateTime mtime = File.GetLastWriteTimeUtc(path);
                if (mtime >= bestWrite)
                {
                    bestWrite = mtime;
                    best = path;
                }
            }
            return best;
        }
        catch
        {
            return null;
        }
    }

    private static DateTimeOffset? FindLatestInRange(List<DateTimeOffset> sortedAscending, DateTimeOffset lowerBound, DateTimeOffset upperBound)
    {
        if (sortedAscending.Count == 0 || upperBound < lowerBound) return null;
        int lo = 0, hi = sortedAscending.Count - 1, pos = -1;
        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (sortedAscending[mid] <= upperBound)
            {
                pos = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return pos >= 0 && sortedAscending[pos] >= lowerBound ? sortedAscending[pos] : null;
    }

    private static bool IsModelOutputItemType(string itemType)
        => itemType.Equals("Reasoning", StringComparison.OrdinalIgnoreCase)
           || itemType.Equals("AgentMessage", StringComparison.OrdinalIgnoreCase)
           || itemType.Equals("Text", StringComparison.OrdinalIgnoreCase)
           || itemType.Equals("AssistantMessage", StringComparison.OrdinalIgnoreCase);

    private static bool IsPreRequestResponseItem(string itemType, string role)
        => itemType.Equals("function_call_output", StringComparison.OrdinalIgnoreCase)
           || itemType.Equals("custom_tool_call_output", StringComparison.OrdinalIgnoreCase)
           || itemType.Equals("local_shell_call_output", StringComparison.OrdinalIgnoreCase)
           || itemType.Equals("computer_call_output", StringComparison.OrdinalIgnoreCase)
           || (itemType.Equals("message", StringComparison.OrdinalIgnoreCase)
               && (role.Equals("user", StringComparison.OrdinalIgnoreCase)
                   || role.Equals("developer", StringComparison.OrdinalIgnoreCase)
                   || role.Equals("system", StringComparison.OrdinalIgnoreCase)));

    private static bool IsModelOutputResponseItem(string itemType, string role)
        => itemType.Equals("reasoning", StringComparison.OrdinalIgnoreCase)
           || itemType.Equals("function_call", StringComparison.OrdinalIgnoreCase)
           || itemType.Equals("custom_tool_call", StringComparison.OrdinalIgnoreCase)
           || itemType.Equals("web_search_call", StringComparison.OrdinalIgnoreCase)
           || itemType.Equals("local_shell_call", StringComparison.OrdinalIgnoreCase)
           || itemType.Equals("computer_call", StringComparison.OrdinalIgnoreCase)
           || (itemType.Equals("message", StringComparison.OrdinalIgnoreCase)
               && role.Equals("assistant", StringComparison.OrdinalIgnoreCase));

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

    private static bool TryGetLong(JsonElement obj, string prop, out long value)
    {
        value = 0;
        if (!obj.TryGetProperty(prop, out var el)) return false;
        return el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out value);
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
