using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Core.Enhancement.Telemetry;

/// <summary>
/// 解析 Antigravity 的本地会话数据（移植上游 session-parser.mjs）：
/// 把 transcript.jsonl 的步骤、会话库里的生成记录和 task.md 汇成一次"会话状态"——
/// 上下文窗口、速度与用量统计、每一轮对话、每次请求、错误和任务进度。
/// 全程只读，不改动客户端的任何文件；采用 UTF-8 流式逐行读取与按轮次增量偏移缓存，避免大文件重复全量读取。
/// </summary>
internal sealed class SessionParser(ConversationDatabaseReader database, Func<double> now)
{
    private const int MaxCompactCacheEntries = 4;
    private const int MaxFullCacheEntries = 2;
    private const int TailSampleLength = 64;

    private static readonly Regex ValidId = new(@"^[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}$", RegexOptions.Compiled);
    private static readonly Regex InterruptedStream = new(@"^Error: The stream was interrupted", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ModelSelection = new(@"changed setting `Model Selection` from .*? to ([^\n]+?)\.", RegexOptions.Compiled);
    private static readonly Regex UserRequest = new(@"<USER_REQUEST>([\s\S]*?)</USER_REQUEST>", RegexOptions.Compiled);
    private static readonly Regex CommandNames = new("run_command|command_status", RegexOptions.Compiled);
    private static readonly Regex ReadNames = new("read_file|view_file|list_dir", RegexOptions.Compiled);
    private static readonly Regex EditNames = new("write_file|edit_file|replace_file", RegexOptions.Compiled);
    private static readonly Regex SearchNames = new("search|find_by_name", RegexOptions.Compiled);
    private static readonly Regex ResultTimestampLines = new(@"^(Created At|Completed At):[^\r\n]*[\r\n]+", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly string[] HookEventFiles = { "telemetry.jsonl", "powertools-telemetry.jsonl" };

    private readonly object _gate = new();
    private readonly Dictionary<string, (double MtimeMs, string Title)> _titleCache = new(StringComparer.Ordinal);
    private readonly List<CompactCacheEntry> _compactCache = new();
    private readonly List<FullCacheEntry> _fullCache = new();

    /// <summary>最近更新过的 12 个会话及标题（移植 listRecentConversations）。</summary>
    public JsonArray ListRecentConversations(string appDataDir)
    {
        lock (_gate)
        {
            string brain = Path.Combine(appDataDir, "brain");
            var recent = new JsonArray();
            if (!Directory.Exists(brain)) return recent;

            var sessions = new List<(string ConversationId, double UpdatedAtMs)>();
            foreach (var directory in Directory.GetDirectories(brain))
            {
                string name = Path.GetFileName(directory);
                if (!ValidId.IsMatch(name)) continue;
                try
                {
                    sessions.Add((name, LastWriteMs(TranscriptPath(name, appDataDir))));
                }
                catch (FileNotFoundException)
                {
                    // 没有对话记录文件的目录不算会话
                }
                catch (DirectoryNotFoundException)
                {
                    // 没有对话记录文件的目录不算会话
                }
            }

            foreach (var session in sessions.OrderByDescending(session => session.UpdatedAtMs).Take(12))
            {
                string cacheKey = appDataDir + "\0" + session.ConversationId;
                if (!_titleCache.TryGetValue(cacheKey, out var cached) || cached.MtimeMs != session.UpdatedAtMs)
                {
                    string title = ReadFirstUserPrompt(TranscriptPath(session.ConversationId, appDataDir));
                    cached = (session.UpdatedAtMs, title);
                    _titleCache[cacheKey] = cached;
                    if (_titleCache.Count > 24) _titleCache.Remove(_titleCache.Keys.First());
                }
                recent.Add(new JsonObject
                {
                    ["conversationId"] = session.ConversationId,
                    ["updatedAtMs"] = Js.Num(session.UpdatedAtMs),
                    ["title"] = cached.Title,
                    ["updatedAtIso"] = Js.Iso(session.UpdatedAtMs),
                });
            }
            return recent;
        }
    }

    /// <summary>确定要解析哪个会话：指定的 id、环境变量里的 id，或最近的一个（移植 resolveConversationId）。</summary>
    public string ResolveConversationId(string? requestedId, string appDataDir)
    {
        lock (_gate)
        {
            if (!string.IsNullOrEmpty(requestedId))
                return IsStringId(requestedId) && File.Exists(TranscriptPath(requestedId, appDataDir)) ? requestedId : "";
            string? environmentId = Environment.GetEnvironmentVariable("ANTIGRAVITY_CONVERSATION_ID");
            if (IsStringId(environmentId) && File.Exists(TranscriptPath(environmentId!, appDataDir))) return environmentId!;
            return Js.Text(ListRecentConversations(appDataDir)[0]?["conversationId"]) ?? "";
        }
    }

    private static bool IsStringId(string? id) => id is not null && ValidId.IsMatch(id);

    /// <summary>
    /// 解析一个会话的状态（移植 parseSessionData）。
    /// 当 <paramref name="compact"/> 为 true 时（供注入页面的高频实时轮询与轻量摘要使用）：
    /// 启用按轮次增量偏移读取与文件指纹缓存，只保留最后一轮的精简摘要，避免多 MB 工具输出与历史轮次反复构造。
    /// </summary>
    public JsonObject Parse(string? requestedId, bool includeSessions, bool strict, JsonElement? execution, string appDataDir, bool compact = false)
    {
        lock (_gate)
        {
            double nowMs = now();
            string conversationId = strict && string.IsNullOrEmpty(requestedId) ? "" : ResolveConversationId(requestedId, appDataDir);
            JsonArray sessions = includeSessions ? ListRecentConversations(appDataDir) : new JsonArray();
            bool hasConversation = conversationId.Length > 0;
            if (!hasConversation)
                return BuildEmptyState(sessions, nowMs, appDataDir, execution);

            return compact
                ? ParseCompact(conversationId, sessions, execution, appDataDir, nowMs)
                : ParseFull(conversationId, sessions, execution, appDataDir, nowMs);
        }
    }

    private JsonObject BuildEmptyState(JsonArray sessions, double nowMs, string appDataDir, JsonElement? execution)
    {
        var emptyTurns = new JsonArray();
        var emptySteps = new List<ProgressReader.TranscriptStep>();
        JsonObject context = ContextMath.Snapshot(null, 0, null);
        JsonObject multiModel = ContextMath.ModelContexts(new List<Generation>(), new List<double>(), context);
        var contextWindow = (JsonObject)context.DeepClone();
        foreach (var property in multiModel) contextWindow[property.Key] = property.Value?.DeepClone();
        contextWindow["inputTokens"] = 0;
        contextWindow["cacheReadTokens"] = 0;
        contextWindow["outputTokens"] = 0;

        return new JsonObject
        {
            ["conversationId"] = "",
            ["sessions"] = sessions,
            ["modelName"] = "未知模型",
            ["hookEventsCount"] = 0,
            ["contextWindow"] = contextWindow,
            ["telemetry"] = new JsonObject
            {
                ["turnCount"] = 0,
                ["stepCount"] = 0,
                ["modelTimeMs"] = null,
                ["toolTimeMs"] = null,
                ["avgTtftMs"] = null,
                ["tps"] = null,
                ["peakTps"] = null,
                ["latestTps"] = null,
                ["requestCount"] = 0,
                ["errorCount"] = 0,
                ["thinkingTokens"] = 0,
                ["toolCount"] = 0,
                ["timedOutputTokens"] = 0,
                ["generationTimeMs"] = null,
                ["totalTokens"] = 0,
                ["inputTokens"] = 0,
                ["cacheReadTokens"] = 0,
                ["outputTokens"] = 0,
                ["cacheHitPercent"] = null,
            },
            ["turns"] = emptyTurns,
            ["requests"] = new JsonArray(),
            ["errors"] = new JsonArray(),
            ["progress"] = ProgressReader.Read(appDataDir, "", emptyTurns, emptySteps, nowMs, null, execution),
        };
    }

    private JsonObject ParseCompact(string conversationId, JsonArray sessions, JsonElement? execution, string appDataDir, double nowMs)
    {
        string transcriptPath = TranscriptPath(conversationId, appDataDir);
        string dbPath = Path.Combine(appDataDir, "conversations", conversationId + ".db");
        string logsDir = Path.Combine(appDataDir, "brain", conversationId, ".system_generated", "logs");

        var (transcriptStamp, transcriptLength) = FileStampAndLength(transcriptPath);
        string dbStamp = FileStamp(dbPath) + "|" + FileStamp(dbPath + "-wal");
        string hookStamp = FileStamp(Path.Combine(logsDir, HookEventFiles[0])) + "|" + FileStamp(Path.Combine(logsDir, HookEventFiles[1]));
        string cacheKey = appDataDir + "\0" + conversationId;

        CompactCacheEntry? cached = null;
        for (int i = 0; i < _compactCache.Count; i++)
        {
            if (_compactCache[i].Key == cacheKey)
            {
                cached = _compactCache[i];
                break;
            }
        }

        // 快路径 1：transcript、会话库与 hook 日志指纹均未变化 -> 零磁盘读取，仅按最新 execution / nowMs 刷新末轮进度
        if (cached is not null
            && cached.TranscriptStamp == transcriptStamp
            && cached.DbStamp == dbStamp
            && cached.HookStamp == hookStamp)
        {
            TouchCache(_compactCache, cached, MaxCompactCacheEntries);
            return MaterializeCompactReply(cached, conversationId, sessions, execution, appDataDir, nowMs);
        }

        DatabaseValue? databaseValue = database.Read(appDataDir, conversationId);
        int hookEventsCount = cached is not null && cached.HookStamp == hookStamp
            ? cached.HookEventsCount
            : HookEventFiles.Sum(name => CountJsonLines(Path.Combine(logsDir, name)));

        // 快路径 2：transcript 仅在尾部追加 -> 校验末轮起点前 64 字节指纹后，直接 Seek 到当前轮起点，跳过前方数十 MB 已完成轮次
        CompactPrefixState prefix;
        long startOffset = 0;
        bool usedIncremental = false;
        if (cached is not null
            && cached.PrefixEndOffset > 0
            && transcriptLength >= cached.PrefixEndOffset
            && (cached.PrefixHadDb || databaseValue is null)
            && VerifyTailSample(transcriptPath, cached.PrefixEndOffset, cached.PrefixTailSample))
        {
            prefix = cached.Prefix.Clone();
            startOffset = cached.PrefixEndOffset;
            usedIncremental = true;
        }
        else
        {
            prefix = new CompactPrefixState();
        }

        long prefixEndOffset = usedIncremental ? cached!.PrefixEndOffset : 0;
        var currentSteps = new List<(ProgressReader.TranscriptStep Step, long Offset)>();

        void FoldTurnSteps(List<(ProgressReader.TranscriptStep Step, long Offset)> turnSteps)
        {
            if (turnSteps.Count == 0) return;
            for (int i = 0; i < turnSteps.Count; i++)
            {
                var step = turnSteps[i].Step;
                prefix.StepCount++;
                StepTimes? timing = databaseValue is not null ? databaseValue.Times.GetValueOrDefault(step.StepIndex) : null;
                double? createdMs = timing?.CreatedMs ?? (step.CreatedAt is { } createdAt ? Js.DateParse(createdAt) : null);
                string content = step.Content ?? "";

                if (step.Type == "USER_INPUT")
                {
                    if (InterruptedStream.IsMatch(content)) continue;
                    Match selected = ModelSelection.Match(content);
                    if (selected.Success) prefix.ModelName = Js.Trim(selected.Groups[1].Value);
                    prefix.CompletedTurnCount++;
                    continue;
                }

                if (step.Type == "PLANNER_RESPONSE")
                {
                    double input = step.InputTokens;
                    double cachedTok = step.CacheReadTokens;
                    double output = step.OutputTokens;
                    prefix.TotalInput += input;
                    prefix.TotalCache += cachedTok;
                    prefix.TotalOutput += output;
                    if (input + cachedTok + output != 0)
                    {
                        prefix.LatestInput = input;
                        prefix.LatestCache = cachedTok;
                        prefix.LatestOutput = output;
                    }

                    double? duration = Elapsed(createdMs, timing?.FinishedMs ?? timing?.CompletedMs);
                    double? timeToFirstToken = Elapsed(createdMs, timing?.ViewableMs);
                    if (duration is { } elapsed && output > 0)
                    {
                        prefix.ModelTimeMs += elapsed;
                        if (Elapsed(timing?.ViewableMs, timing?.FinishedMs) is { } streamMs && streamMs > 0)
                        {
                            prefix.TimedOutputTokens += output;
                            prefix.GenerationTimeMs += streamMs;
                        }
                        if (timeToFirstToken is { } firstToken) prefix.Ttfts.Add(firstToken);
                    }

                    if (step.ToolCalls is { } callsElement)
                    {
                        int c = 0;
                        foreach (var _ in callsElement.EnumerateArray())
                        {
                            var result = i + 1 + c < turnSteps.Count ? turnSteps[i + 1 + c].Step : null;
                            string resultContent = result is { } generic && generic.Type == "GENERIC" ? generic.Content ?? "" : "";
                            StepTimes? resultTiming = databaseValue is not null && result is { } timedStep ? databaseValue.Times.GetValueOrDefault(timedStep.StepIndex) : null;
                            double? start = resultTiming?.StartedMs ?? MatchTime(resultContent, "Created At");
                            double? end = resultTiming?.CompletedMs ?? MatchTime(resultContent, "Completed At");
                            if (Elapsed(start, end) is not null) prefix.ToolIntervals.Add((start!.Value, end!.Value));
                            if (prefix.CompletedTurnCount > 0) prefix.ToolCount++;
                            else prefix.OrphanToolCount++;
                            c++;
                        }
                    }
                }
                else if (step.Type == "ERROR_MESSAGE")
                {
                    prefix.ErrorStepCount++;
                }
            }
            if (prefix.ToolIntervals.Count > 64)
                prefix.ToolIntervals = MergeIntervals(prefix.ToolIntervals);
        }

        ReadUtf8Lines(transcriptPath, startOffset, (utf8Line, lineOffset) =>
        {
            ProgressReader.TranscriptStep step;
            try
            {
                using var doc = JsonDocument.Parse(utf8Line);
                step = ProgressReader.TranscriptStep.FromJson(doc.RootElement, compact: true);
            }
            catch (JsonException)
            {
                return;
            }

            if (step.Type == "USER_INPUT" && !InterruptedStream.IsMatch(step.Content ?? ""))
            {
                if (currentSteps.Count > 0)
                {
                    FoldTurnSteps(currentSteps);
                    currentSteps.Clear();
                }
                prefixEndOffset = lineOffset;
            }
            currentSteps.Add((step, lineOffset));
        });

        // 保留一份干净的前缀状态（不含当前轮），用于下次尾部追加时直接 Seek 续读
        CompactPrefixState savedPrefix = prefix.Clone();
        savedPrefix.ToolIntervals = MergeIntervals(savedPrefix.ToolIntervals);
        byte[] prefixTailSample = prefixEndOffset > 0 ? ReadTailSample(transcriptPath, prefixEndOffset) : Array.Empty<byte>();

        // 在前缀基础上合并当前最后一轮的步骤
        var lastTurnSteps = new List<ProgressReader.TranscriptStep>(currentSteps.Count);
        foreach (var item in currentSteps) lastTurnSteps.Add(item.Step);

        string modelName = prefix.ModelName;
        double totalInput = prefix.TotalInput, totalCache = prefix.TotalCache, totalOutput = prefix.TotalOutput;
        double latestInput = prefix.LatestInput, latestCache = prefix.LatestCache, latestOutput = prefix.LatestOutput;
        double orphanToolCount = prefix.OrphanToolCount;
        double toolCount = prefix.ToolCount;
        int errorStepCount = prefix.ErrorStepCount;
        double modelTimeMs = prefix.ModelTimeMs, timedOutputTokens = prefix.TimedOutputTokens, generationTimeMs = prefix.GenerationTimeMs;
        var ttfts = new List<double>(prefix.Ttfts);
        var toolIntervals = new List<(double Start, double End)>(prefix.ToolIntervals);

        TurnState? lastTurn = null;
        for (int i = 0; i < lastTurnSteps.Count; i++)
        {
            var step = lastTurnSteps[i];
            StepTimes? timing = databaseValue is not null ? databaseValue.Times.GetValueOrDefault(step.StepIndex) : null;
            double? createdMs = timing?.CreatedMs ?? (step.CreatedAt is { } createdAt ? Js.DateParse(createdAt) : null);
            double? completedMs = timing?.CompletedMs ?? timing?.FinishedMs;
            string content = step.Content ?? "";

            if (step.Type == "USER_INPUT")
            {
                if (InterruptedStream.IsMatch(content)) continue;
                Match selected = ModelSelection.Match(content);
                if (selected.Success) modelName = Js.Trim(selected.Groups[1].Value);
                string prompt = CleanPrompt(step.Content);
                lastTurn = new TurnState
                {
                    Node = new JsonObject
                    {
                        ["turnNumber"] = prefix.CompletedTurnCount + 1,
                        ["stepIndexStart"] = IndexNode(step),
                        ["stepIndexEnd"] = IndexNode(step),
                        ["prompt"] = "",
                        ["promptTitle"] = Js.Slice(prompt.Split('\n')[0], 0, 90),
                        ["startedAtMs"] = Js.Num(createdMs),
                        ["startedAtIso"] = Js.Iso(createdMs),
                        ["completedAtMs"] = null,
                        ["completedAtIso"] = null,
                        ["durationMs"] = null,
                        ["workedDurationMs"] = null,
                        ["inputTokens"] = 0,
                        ["cacheReadTokens"] = 0,
                        ["outputTokens"] = 0,
                        ["contextTokens"] = 0,
                        ["stepCount"] = 0,
                        ["toolCalls"] = new JsonArray(),
                        ["toolGroups"] = new JsonArray(),
                        ["assistantPreview"] = "",
                        ["status"] = "running",
                    },
                };
                continue;
            }

            if (lastTurn is not null)
            {
                lastTurn.StepCount++;
                lastTurn.Node["stepCount"] = lastTurn.StepCount;
                lastTurn.Node["stepIndexEnd"] = IndexNode(step);
                if (step.Type is "PLANNER_RESPONSE" or "GENERIC" or "ERROR_MESSAGE"
                    && completedMs is { } finished && finished > (lastTurn.CompletedAtMs ?? 0))
                {
                    lastTurn.CompletedAtMs = finished;
                    lastTurn.Node["completedAtMs"] = Js.Num(finished);
                }
            }

            if (step.Type == "PLANNER_RESPONSE")
            {
                if (lastTurn is not null) lastTurn.Node["status"] = "running";
                double input = step.InputTokens;
                double cachedTok = step.CacheReadTokens;
                double output = step.OutputTokens;
                totalInput += input;
                totalCache += cachedTok;
                totalOutput += output;
                if (lastTurn is not null)
                {
                    lastTurn.InputTokens += input;
                    lastTurn.CacheReadTokens += cachedTok;
                    lastTurn.OutputTokens += output;
                    lastTurn.Node["inputTokens"] = Js.Num(lastTurn.InputTokens);
                    lastTurn.Node["cacheReadTokens"] = Js.Num(lastTurn.CacheReadTokens);
                    lastTurn.Node["outputTokens"] = Js.Num(lastTurn.OutputTokens);
                }
                if (input + cachedTok + output != 0)
                {
                    latestInput = input;
                    latestCache = cachedTok;
                    latestOutput = output;
                    if (lastTurn is not null)
                    {
                        lastTurn.ContextTokens = input + cachedTok;
                        lastTurn.Node["contextTokens"] = Js.Num(lastTurn.ContextTokens);
                    }
                }

                double? duration = Elapsed(createdMs, timing?.FinishedMs ?? timing?.CompletedMs);
                double? timeToFirstToken = Elapsed(createdMs, timing?.ViewableMs);
                if (duration is { } elapsed && output > 0)
                {
                    modelTimeMs += elapsed;
                    if (Elapsed(timing?.ViewableMs, timing?.FinishedMs) is { } streamMs && streamMs > 0)
                    {
                        timedOutputTokens += output;
                        generationTimeMs += streamMs;
                    }
                    if (timeToFirstToken is { } firstToken) ttfts.Add(firstToken);
                }

                var calls = step.ToolCalls is { } callsElement ? callsElement.EnumerateArray().ToList() : new List<JsonElement>();
                for (int c = 0; c < calls.Count; c++)
                {
                    var result = i + 1 + c < lastTurnSteps.Count ? lastTurnSteps[i + 1 + c] : null;
                    string resultContent = result is { } generic && generic.Type == "GENERIC" ? generic.Content ?? "" : "";
                    StepTimes? resultTiming = databaseValue is not null && result is { } timedStep ? databaseValue.Times.GetValueOrDefault(timedStep.StepIndex) : null;
                    double? start = resultTiming?.StartedMs ?? MatchTime(resultContent, "Created At");
                    double? end = resultTiming?.CompletedMs ?? MatchTime(resultContent, "Completed At");
                    double? durationMs = Elapsed(start, end);
                    if (durationMs is not null) toolIntervals.Add((start!.Value, end!.Value));
                    if (lastTurn is not null)
                    {
                        toolCount++;
                        if (end is { } ended && ended > (lastTurn.CompletedAtMs ?? 0))
                        {
                            lastTurn.CompletedAtMs = ended;
                            lastTurn.Node["completedAtMs"] = Js.Num(ended);
                        }
                        // 仅为 ProgressReader 保留轻量工具活动摘要，绝不携带 1600 字 outputPreview 与巨型 args
                        var toolCall = new JsonObject
                        {
                            ["id"] = $"step-{IndexText(step)}-tool-{c}",
                            ["stepIndex"] = IndexNode(step),
                        };
                        JsonObject kind = Classify(calls[c], maxDetailLength: 240);
                        foreach (var property in kind) toolCall[property.Key] = property.Value?.DeepClone();
                        toolCall["startedAtIso"] = Js.Iso(start);
                        toolCall["completedAtIso"] = Js.Iso(end);
                        toolCall["durationMs"] = Js.Num(durationMs);
                        lastTurn.Node["toolCalls"]!.AsArray().Add(toolCall);
                    }
                    else
                    {
                        orphanToolCount++;
                    }
                }
                if (lastTurn is not null && calls.Count == 0 && content.Length > 0) lastTurn.Node["status"] = "complete";
            }
            if (step.Type == "ERROR_MESSAGE")
            {
                errorStepCount++;
                if (lastTurn is not null) lastTurn.Node["status"] = "error";
            }
        }

        double toolTimeMs = SumMergedIntervals(toolIntervals);
        int totalTurnCount = prefix.CompletedTurnCount + (lastTurn is not null ? 1 : 0);
        int totalStepCount = prefix.StepCount + lastTurnSteps.Count;

        Generation? latestGeneration = databaseValue?.Generations.LastOrDefault(generation => generation.Context is not null || (generation.ProviderInputTokens ?? 0) > 0);
        if (!string.IsNullOrEmpty(latestGeneration?.ModelName)) modelName = latestGeneration.ModelName;

        var timed = databaseValue?.Generations
            .Where(generation => generation.OutputTokens > 0 && (generation.StreamingMs ?? 0) > 0 && generation.TtftMs is not null)
            .ToList() ?? new List<Generation>();
        if (timed.Count > 0)
        {
            modelTimeMs = timed.Sum(generation => generation.TtftMs!.Value + generation.StreamingMs!.Value);
            generationTimeMs = timed.Sum(generation => generation.StreamingMs!.Value);
            timedOutputTokens = timed.Sum(generation => generation.OutputTokens);
            ttfts = timed.Select(generation => generation.TtftMs!.Value).ToList();
        }

        JsonObject context = ContextMath.Snapshot(latestGeneration, latestInput + latestCache, databaseValue?.LatestCheckpoint);
        JsonObject multiModel = ContextMath.ModelContexts(databaseValue?.Generations ?? new List<Generation>(), databaseValue?.CheckpointSteps ?? new List<double>(), context);
        List<JsonObject> requests = RequestEvents.Build(databaseValue, conversationId);
        if (totalInput + totalCache + totalOutput == 0 && requests.Count > 0)
        {
            foreach (var request in requests)
            {
                totalInput += PositiveNumber(request["inputTokens"]);
                totalCache += PositiveNumber(request["cacheReadTokens"]);
                totalOutput += PositiveNumber(request["outputTokens"]);
            }
        }
        double totalInputAndCache = totalInput + totalCache;

        var speeds = requests.Select(request => Js.Finite(request["tps"])).Where(speed => speed is not null).Select(speed => speed!.Value).ToList();
        var completeRequests = requests.Where(request => Js.Finite(request["tps"]) is not null && (Js.Finite(request["outputTokens"]) ?? 0) > 0).ToList();
        double requestDuration = completeRequests.Sum(request => (Js.Finite(request["tpsDurationMs"]) ?? 0) > 0
            ? Js.Finite(request["tpsDurationMs"])!.Value
            : Js.Finite(request["durationMs"]) ?? 0);

        var contextWindow = (JsonObject)context.DeepClone();
        foreach (var property in multiModel) contextWindow[property.Key] = property.Value?.DeepClone();
        contextWindow["inputTokens"] = Js.Num(latestGeneration?.InputTokens ?? latestInput);
        contextWindow["cacheReadTokens"] = Js.Num(latestGeneration?.CacheReadTokens ?? latestCache);
        contextWindow["outputTokens"] = Js.Num(latestGeneration?.OutputTokens ?? latestOutput);

        var telemetry = new JsonObject
        {
            ["turnCount"] = totalTurnCount,
            ["stepCount"] = totalStepCount,
            ["modelTimeMs"] = Js.Num(modelTimeMs != 0 ? modelTimeMs : null),
            ["toolTimeMs"] = Js.Num(toolIntervals.Count > 0 ? toolTimeMs : null),
            ["avgTtftMs"] = Js.Num(ttfts.Count > 0 ? Js.Round(ttfts.Sum() / ttfts.Count) : null),
            ["tps"] = Js.Num(requestDuration > 0 ? Js.ToFixed1(completeRequests.Sum(request => Js.Number(request["outputTokens"])) * 1000 / requestDuration) : null),
            ["peakTps"] = Js.Num(speeds.Count > 0 ? speeds.Max() : null),
            ["latestTps"] = Js.Num(speeds.Count > 0 ? speeds[^1] : null),
            ["requestCount"] = requests.Count,
            ["errorCount"] = errorStepCount + requests.Count(request => Js.Truthy(request["error"])),
            ["thinkingTokens"] = Js.Num(requests.Sum(request => Js.Number(request["thinkingTokens"]))),
            ["toolCount"] = Js.Num(toolCount + orphanToolCount),
            ["timedOutputTokens"] = Js.Num(timedOutputTokens),
            ["generationTimeMs"] = Js.Num(generationTimeMs != 0 ? generationTimeMs : null),
            ["totalTokens"] = Js.Num(totalInputAndCache + totalOutput),
            ["inputTokens"] = Js.Num(totalInput),
            ["cacheReadTokens"] = Js.Num(totalCache),
            ["outputTokens"] = Js.Num(totalOutput),
            ["cacheHitPercent"] = Js.Num(totalInputAndCache > 0 ? Js.ToFixed1(totalCache / totalInputAndCache * 100) : null),
        };

        var entry = new CompactCacheEntry
        {
            Key = cacheKey,
            TranscriptStamp = transcriptStamp,
            DbStamp = dbStamp,
            HookStamp = hookStamp,
            PrefixEndOffset = prefixEndOffset,
            PrefixTailSample = prefixTailSample,
            PrefixHadDb = databaseValue is not null,
            Prefix = savedPrefix,
            ModelName = modelName.Length > 0 ? modelName : "未知模型",
            HookEventsCount = hookEventsCount,
            ContextWindow = contextWindow,
            Telemetry = telemetry,
            RawLastTurn = lastTurn?.Node,
            LastTurnSteps = lastTurnSteps,
            Requests = requests,
            DatabaseValue = databaseValue,
        };
        TouchCache(_compactCache, entry, MaxCompactCacheEntries);
        return MaterializeCompactReply(entry, conversationId, sessions, execution, appDataDir, nowMs);
    }

    private static JsonObject MaterializeCompactReply(
        CompactCacheEntry entry,
        string conversationId,
        JsonArray sessions,
        JsonElement? execution,
        string appDataDir,
        double nowMs)
    {
        var progressTurns = new JsonArray();
        JsonObject? resolvedLastTurn = null;
        if (entry.RawLastTurn is not null)
        {
            var lastTurnClone = (JsonObject)entry.RawLastTurn.DeepClone();
            JsonObject? resolved = ProgressReader.ResolveTurnExecution(lastTurnClone, execution, conversationId, entry.LastTurnSteps);
            resolvedLastTurn = resolved ?? lastTurnClone;
            double? completedAt = Js.Finite(resolvedLastTurn["completedAtMs"]);
            resolvedLastTurn["completedAtIso"] = Js.Iso(completedAt);
            double? durationMs = Elapsed(Js.Finite(resolvedLastTurn["startedAtMs"]), completedAt);
            resolvedLastTurn["durationMs"] = Js.Num(durationMs);
            resolvedLastTurn["workedDurationMs"] = Js.Num(durationMs);
            progressTurns.Add(resolvedLastTurn);
        }

        JsonObject progress = ProgressReader.Read(appDataDir, conversationId, progressTurns, entry.LastTurnSteps, nowMs, entry.DatabaseValue, execution);

        // ProgressReader 已消费完 recentActivity 与 lastToolEnd，直接复用该数组并清空 toolCalls/toolGroups 避免重复挂父节点与传输膨胀
        if (resolvedLastTurn is not null)
        {
            resolvedLastTurn["toolCalls"] = new JsonArray();
            resolvedLastTurn["toolGroups"] = new JsonArray();
        }

        return new JsonObject
        {
            ["conversationId"] = conversationId,
            ["sessions"] = sessions,
            ["modelName"] = entry.ModelName,
            ["hookEventsCount"] = entry.HookEventsCount,
            ["contextWindow"] = entry.ContextWindow.DeepClone(),
            ["telemetry"] = entry.Telemetry.DeepClone(),
            ["turns"] = progressTurns,
            ["requests"] = new JsonArray(entry.Requests.Select(request => (JsonNode)request.DeepClone()).ToArray()),
            ["errors"] = new JsonArray(),
            ["progress"] = progress,
        };
    }

    private JsonObject ParseFull(string conversationId, JsonArray sessions, JsonElement? execution, string appDataDir, double nowMs)
    {
        string transcriptPath = TranscriptPath(conversationId, appDataDir);
        string dbPath = Path.Combine(appDataDir, "conversations", conversationId + ".db");
        string logsDir = Path.Combine(appDataDir, "brain", conversationId, ".system_generated", "logs");

        string transcriptStamp = FileStamp(transcriptPath);
        string dbStamp = FileStamp(dbPath) + "|" + FileStamp(dbPath + "-wal");
        string hookStamp = FileStamp(Path.Combine(logsDir, HookEventFiles[0])) + "|" + FileStamp(Path.Combine(logsDir, HookEventFiles[1]));
        string cacheKey = appDataDir + "\0" + conversationId;

        FullCacheEntry? cached = null;
        for (int i = 0; i < _fullCache.Count; i++)
        {
            if (_fullCache[i].Key == cacheKey)
            {
                cached = _fullCache[i];
                break;
            }
        }

        if (cached is not null
            && cached.TranscriptStamp == transcriptStamp
            && cached.DbStamp == dbStamp
            && cached.HookStamp == hookStamp)
        {
            TouchCache(_fullCache, cached, MaxFullCacheEntries);
            return MaterializeFullReply(cached, conversationId, sessions, execution, appDataDir, nowMs);
        }

        List<ProgressReader.TranscriptStep> steps = ReadLines(transcriptPath);
        DatabaseValue? databaseValue = database.Read(appDataDir, conversationId);
        int hookEventsCount = HookEventFiles.Sum(name => CountJsonLines(Path.Combine(logsDir, name)));

        var turns = new JsonArray();
        TurnState? turn = null;
        string modelName = "";
        double latestInput = 0, latestCache = 0, latestOutput = 0;
        double totalInput = 0, totalCache = 0, totalOutput = 0, orphanToolCount = 0;
        double modelTimeMs = 0, timedOutputTokens = 0, generationTimeMs = 0;
        var ttfts = new List<double>();
        var toolIntervals = new List<(double Start, double End)>();

        for (int i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            StepTimes? timing = databaseValue is not null ? databaseValue.Times.GetValueOrDefault(step.StepIndex) : null;
            double? createdMs = timing?.CreatedMs ?? (step.CreatedAt is { } createdAt ? Js.DateParse(createdAt) : null);
            double? completedMs = timing?.CompletedMs ?? timing?.FinishedMs;
            string content = step.Content ?? "";

            if (step.Type == "USER_INPUT")
            {
                if (InterruptedStream.IsMatch(content)) continue;
                Match selected = ModelSelection.Match(content);
                if (selected.Success) modelName = Js.Trim(selected.Groups[1].Value);
                string prompt = CleanPrompt(step.Content);
                turn = new TurnState
                {
                    Node = new JsonObject
                    {
                        ["turnNumber"] = turns.Count + 1,
                        ["stepIndexStart"] = IndexNode(step),
                        ["stepIndexEnd"] = IndexNode(step),
                        ["prompt"] = prompt,
                        ["promptTitle"] = Js.Slice(prompt.Split('\n')[0], 0, 90),
                        ["startedAtMs"] = Js.Num(createdMs),
                        ["startedAtIso"] = Js.Iso(createdMs),
                        ["completedAtMs"] = null,
                        ["completedAtIso"] = null,
                        ["durationMs"] = null,
                        ["workedDurationMs"] = null,
                        ["inputTokens"] = 0,
                        ["cacheReadTokens"] = 0,
                        ["outputTokens"] = 0,
                        ["contextTokens"] = 0,
                        ["stepCount"] = 0,
                        ["toolCalls"] = new JsonArray(),
                        ["toolGroups"] = new JsonArray(),
                        ["assistantPreview"] = "",
                        ["status"] = "running",
                    },
                };
                turns.Add(turn.Node);
                continue;
            }

            if (turn is not null)
            {
                turn.StepCount++;
                turn.Node["stepCount"] = turn.StepCount;
                turn.Node["stepIndexEnd"] = IndexNode(step);
                if (step.Type is "PLANNER_RESPONSE" or "GENERIC" or "ERROR_MESSAGE"
                    && completedMs is { } finished && finished > (turn.CompletedAtMs ?? 0))
                {
                    turn.CompletedAtMs = finished;
                    turn.Node["completedAtMs"] = Js.Num(finished);
                }
            }

            if (step.Type == "PLANNER_RESPONSE")
            {
                if (turn is not null) turn.Node["status"] = "running";
                double input = step.InputTokens;
                double cachedTok = step.CacheReadTokens;
                double output = step.OutputTokens;
                totalInput += input;
                totalCache += cachedTok;
                totalOutput += output;
                if (turn is not null)
                {
                    turn.InputTokens += input;
                    turn.CacheReadTokens += cachedTok;
                    turn.OutputTokens += output;
                    turn.Node["inputTokens"] = Js.Num(turn.InputTokens);
                    turn.Node["cacheReadTokens"] = Js.Num(turn.CacheReadTokens);
                    turn.Node["outputTokens"] = Js.Num(turn.OutputTokens);
                }
                if (input + cachedTok + output != 0)
                {
                    latestInput = input;
                    latestCache = cachedTok;
                    latestOutput = output;
                    if (turn is not null)
                    {
                        turn.ContextTokens = input + cachedTok;
                        turn.Node["contextTokens"] = Js.Num(turn.ContextTokens);
                    }
                }
                if (turn is not null && content.Length > 0) turn.Node["assistantPreview"] = Js.Slice(content, 0, 240);

                double? duration = Elapsed(createdMs, timing?.FinishedMs ?? timing?.CompletedMs);
                double? timeToFirstToken = Elapsed(createdMs, timing?.ViewableMs);
                if (duration is { } elapsed && output > 0)
                {
                    modelTimeMs += elapsed;
                    if (Elapsed(timing?.ViewableMs, timing?.FinishedMs) is { } streamMs && streamMs > 0)
                    {
                        timedOutputTokens += output;
                        generationTimeMs += streamMs;
                    }
                    if (timeToFirstToken is { } firstToken) ttfts.Add(firstToken);
                }

                var calls = step.ToolCalls is { } callsElement ? callsElement.EnumerateArray().ToList() : new List<JsonElement>();
                for (int c = 0; c < calls.Count; c++)
                {
                    var result = i + 1 + c < steps.Count ? steps[i + 1 + c] : null;
                    string resultContent = result is { } generic && generic.Type == "GENERIC" ? generic.Content ?? "" : "";
                    StepTimes? resultTiming = databaseValue is not null && result is { } timedStep ? databaseValue.Times.GetValueOrDefault(timedStep.StepIndex) : null;
                    double? start = resultTiming?.StartedMs ?? MatchTime(resultContent, "Created At");
                    double? end = resultTiming?.CompletedMs ?? MatchTime(resultContent, "Completed At");
                    double? durationMs = Elapsed(start, end);
                    if (durationMs is not null) toolIntervals.Add((start!.Value, end!.Value));
                    if (turn is not null)
                    {
                        if (end is { } ended && ended > (turn.CompletedAtMs ?? 0))
                        {
                            turn.CompletedAtMs = ended;
                            turn.Node["completedAtMs"] = Js.Num(ended);
                        }
                        var toolCall = new JsonObject
                        {
                            ["id"] = $"step-{IndexText(step)}-tool-{c}",
                            ["stepIndex"] = IndexNode(step),
                        };
                        JsonObject kind = Classify(calls[c]);
                        foreach (var property in kind) toolCall[property.Key] = property.Value?.DeepClone();
                        toolCall["startedAtIso"] = Js.Iso(start);
                        toolCall["completedAtIso"] = Js.Iso(end);
                        toolCall["durationMs"] = Js.Num(durationMs);
                        toolCall["outputPreview"] = Js.Slice(ResultTimestampLines.Replace(resultContent, ""), 0, 1600);
                        turn.Node["toolCalls"]!.AsArray().Add(toolCall);
                    }
                    else
                    {
                        orphanToolCount++;
                    }
                }
                if (turn is not null && calls.Count == 0 && content.Length > 0) turn.Node["status"] = "complete";
            }
            if (turn is not null && step.Type == "ERROR_MESSAGE") turn.Node["status"] = "error";
        }

        double toolTimeMs = SumMergedIntervals(toolIntervals);

        Generation? latestGeneration = databaseValue?.Generations.LastOrDefault(generation => generation.Context is not null || (generation.ProviderInputTokens ?? 0) > 0);
        if (!string.IsNullOrEmpty(latestGeneration?.ModelName)) modelName = latestGeneration.ModelName;

        // 模型方的计时随每次生成记录一起保存，比从对话记录推算的更准
        var timed = databaseValue?.Generations
            .Where(generation => generation.OutputTokens > 0 && (generation.StreamingMs ?? 0) > 0 && generation.TtftMs is not null)
            .ToList() ?? new List<Generation>();
        if (timed.Count > 0)
        {
            modelTimeMs = timed.Sum(generation => generation.TtftMs!.Value + generation.StreamingMs!.Value);
            generationTimeMs = timed.Sum(generation => generation.StreamingMs!.Value);
            timedOutputTokens = timed.Sum(generation => generation.OutputTokens);
            ttfts = timed.Select(generation => generation.TtftMs!.Value).ToList();
        }

        JsonObject context = ContextMath.Snapshot(latestGeneration, latestInput + latestCache, databaseValue?.LatestCheckpoint);
        JsonObject multiModel = ContextMath.ModelContexts(databaseValue?.Generations ?? new List<Generation>(), databaseValue?.CheckpointSteps ?? new List<double>(), context);
        List<JsonObject> requests = RequestEvents.Build(databaseValue, conversationId);
        if (totalInput + totalCache + totalOutput == 0 && requests.Count > 0)
        {
            foreach (var request in requests)
            {
                totalInput += PositiveNumber(request["inputTokens"]);
                totalCache += PositiveNumber(request["cacheReadTokens"]);
                totalOutput += PositiveNumber(request["outputTokens"]);
            }
        }
        double totalInputAndCache = totalInput + totalCache;

        var errors = new JsonArray();
        foreach (var step in steps.Where(step => step.Type == "ERROR_MESSAGE"))
        {
            StepTimes? errorTiming = databaseValue is not null ? databaseValue.Times.GetValueOrDefault(step.StepIndex) : null;
            errors.Add(new JsonObject
            {
                ["id"] = "step-" + IndexText(step),
                ["timestampMs"] = Js.Num(errorTiming?.CreatedMs ?? (step.CreatedAt is { } createdAt ? Js.DateParse(createdAt) : null)),
                ["message"] = step.Content ?? "",
                ["stepIndex"] = IndexNode(step),
            });
        }

        var speeds = requests.Select(request => Js.Finite(request["tps"])).Where(speed => speed is not null).Select(speed => speed!.Value).ToList();
        var completeRequests = requests.Where(request => Js.Finite(request["tps"]) is not null && (Js.Finite(request["outputTokens"]) ?? 0) > 0).ToList();
        double requestDuration = completeRequests.Sum(request => (Js.Finite(request["tpsDurationMs"]) ?? 0) > 0
            ? Js.Finite(request["tpsDurationMs"])!.Value
            : Js.Finite(request["durationMs"]) ?? 0);

        var contextWindow = (JsonObject)context.DeepClone();
        foreach (var property in multiModel) contextWindow[property.Key] = property.Value?.DeepClone();
        contextWindow["inputTokens"] = Js.Num(latestGeneration?.InputTokens ?? latestInput);
        contextWindow["cacheReadTokens"] = Js.Num(latestGeneration?.CacheReadTokens ?? latestCache);
        contextWindow["outputTokens"] = Js.Num(latestGeneration?.OutputTokens ?? latestOutput);

        var telemetry = new JsonObject
        {
            ["turnCount"] = turns.Count,
            ["stepCount"] = steps.Count,
            ["modelTimeMs"] = Js.Num(modelTimeMs != 0 ? modelTimeMs : null),
            ["toolTimeMs"] = Js.Num(toolIntervals.Count > 0 ? toolTimeMs : null),
            ["avgTtftMs"] = Js.Num(ttfts.Count > 0 ? Js.Round(ttfts.Sum() / ttfts.Count) : null),
            ["tps"] = Js.Num(requestDuration > 0 ? Js.ToFixed1(completeRequests.Sum(request => Js.Number(request["outputTokens"])) * 1000 / requestDuration) : null),
            ["peakTps"] = Js.Num(speeds.Count > 0 ? speeds.Max() : null),
            ["latestTps"] = Js.Num(speeds.Count > 0 ? speeds[^1] : null),
            ["requestCount"] = requests.Count,
            ["errorCount"] = errors.Count + requests.Count(request => Js.Truthy(request["error"])),
            ["thinkingTokens"] = Js.Num(requests.Sum(request => Js.Number(request["thinkingTokens"]))),
            ["toolCount"] = Js.Num(turns.Sum(entry => entry!["toolCalls"]!.AsArray().Count) + orphanToolCount),
            ["timedOutputTokens"] = Js.Num(timedOutputTokens),
            ["generationTimeMs"] = Js.Num(generationTimeMs != 0 ? generationTimeMs : null),
            ["totalTokens"] = Js.Num(totalInputAndCache + totalOutput),
            ["inputTokens"] = Js.Num(totalInput),
            ["cacheReadTokens"] = Js.Num(totalCache),
            ["outputTokens"] = Js.Num(totalOutput),
            ["cacheHitPercent"] = Js.Num(totalInputAndCache > 0 ? Js.ToFixed1(totalCache / totalInputAndCache * 100) : null),
        };

        // 仅保留最后一轮的步骤供缓存命中时重算 ProgressReader；不把历史全部步骤留在缓存里
        double lastTurnStart = turns.Count > 0 ? Js.Finite(turns[^1]?["stepIndexStart"]) ?? double.NaN : double.NaN;
        var lastTurnSteps = double.IsFinite(lastTurnStart)
            ? steps.Where(step => step.StepIndex >= lastTurnStart).ToList()
            : new List<ProgressReader.TranscriptStep>();

        var entry = new FullCacheEntry
        {
            Key = cacheKey,
            TranscriptStamp = transcriptStamp,
            DbStamp = dbStamp,
            HookStamp = hookStamp,
            ModelName = modelName.Length > 0 ? modelName : "未知模型",
            HookEventsCount = hookEventsCount,
            ContextWindow = contextWindow,
            Telemetry = telemetry,
            RawTurns = turns,
            LastTurnSteps = lastTurnSteps,
            Requests = requests,
            Errors = errors,
            DatabaseValue = databaseValue,
        };
        TouchCache(_fullCache, entry, MaxFullCacheEntries);
        return MaterializeFullReply(entry, conversationId, sessions, execution, appDataDir, nowMs);
    }

    private static JsonObject MaterializeFullReply(
        FullCacheEntry entry,
        string conversationId,
        JsonArray sessions,
        JsonElement? execution,
        string appDataDir,
        double nowMs)
    {
        var turns = (JsonArray)entry.RawTurns.DeepClone();
        if (turns.Count > 0)
        {
            JsonObject? lastTurn = turns[^1] as JsonObject;
            JsonObject? resolvedTurn = ProgressReader.ResolveTurnExecution(lastTurn, execution, conversationId, entry.LastTurnSteps);
            if (!ReferenceEquals(resolvedTurn, lastTurn)) turns[^1] = resolvedTurn;
        }
        for (int i = 0; i < turns.Count; i++)
        {
            var current = (JsonObject)turns[i]!;
            if (i < turns.Count - 1 && Js.Text(current["status"]) == "running") current["status"] = "stopped";
            double? completedAt = Js.Finite(current["completedAtMs"]);
            current["completedAtIso"] = Js.Iso(completedAt);
            double? durationMs = Elapsed(Js.Finite(current["startedAtMs"]), completedAt);
            current["durationMs"] = Js.Num(durationMs);
            current["workedDurationMs"] = Js.Num(durationMs);

            var groups = new Dictionary<string, (string GroupKey, string GroupLabel, JsonArray Items)>(StringComparer.Ordinal);
            foreach (var call in current["toolCalls"]!.AsArray())
            {
                string groupKey = Js.String(call?["groupKey"]);
                if (!groups.TryGetValue(groupKey, out var group))
                {
                    group = (groupKey, Js.String(call?["groupLabel"]), new JsonArray());
                    groups[groupKey] = group;
                }
                group.Items.Add(call?.DeepClone());
            }
            current["toolGroups"] = new JsonArray(groups.Values.Select(group => (JsonNode)new JsonObject
            {
                ["groupKey"] = group.GroupKey,
                ["groupLabel"] = group.GroupLabel,
                ["items"] = group.Items,
            }).ToArray());
        }

        return new JsonObject
        {
            ["conversationId"] = conversationId,
            ["sessions"] = sessions,
            ["modelName"] = entry.ModelName,
            ["hookEventsCount"] = entry.HookEventsCount,
            ["contextWindow"] = entry.ContextWindow.DeepClone(),
            ["telemetry"] = entry.Telemetry.DeepClone(),
            ["turns"] = turns,
            ["requests"] = new JsonArray(entry.Requests.Select(request => (JsonNode)request.DeepClone()).ToArray()),
            ["errors"] = entry.Errors.DeepClone(),
            ["progress"] = ProgressReader.Read(appDataDir, conversationId, turns, entry.LastTurnSteps, nowMs, entry.DatabaseValue, execution),
        };
    }

    private static List<(double Start, double End)> MergeIntervals(List<(double Start, double End)> intervals)
    {
        if (intervals.Count <= 1) return new List<(double Start, double End)>(intervals);
        var merged = new List<(double Start, double End)>();
        (double Start, double End)? current = null;
        foreach (var next in intervals.OrderBy(item => item.Start))
        {
            if (current is null || next.Start > current.Value.End)
            {
                if (current is { } closed) merged.Add(closed);
                current = next;
            }
            else
            {
                current = (current.Value.Start, Math.Max(current.Value.End, next.End));
            }
        }
        if (current is { } last) merged.Add(last);
        return merged;
    }

    private static double SumMergedIntervals(List<(double Start, double End)> intervals)
    {
        if (intervals.Count == 0) return 0;
        double total = 0;
        (double Start, double End)? interval = null;
        foreach (var next in intervals.OrderBy(item => item.Start))
        {
            if (interval is null || next.Start > interval.Value.End)
            {
                if (interval is { } closed) total += closed.End - closed.Start;
                interval = next;
            }
            else
            {
                interval = (interval.Value.Start, Math.Max(interval.Value.End, next.End));
            }
        }
        if (interval is { } lastInterval) total += lastInterval.End - lastInterval.Start;
        return total;
    }

    private static void TouchCache<T>(List<T> cache, T entry, int maxSize) where T : class
    {
        cache.RemoveAll(existing => ReferenceEquals(existing, entry));
        if (entry is CompactCacheEntry compactEntry)
            cache.RemoveAll(existing => existing is CompactCacheEntry other && other.Key == compactEntry.Key);
        else if (entry is FullCacheEntry fullEntry)
            cache.RemoveAll(existing => existing is FullCacheEntry other && other.Key == fullEntry.Key);
        cache.Add(entry);
        while (cache.Count > maxSize) cache.RemoveAt(0);
    }

    private sealed class CompactPrefixState
    {
        public int CompletedTurnCount { get; set; }
        public int StepCount { get; set; }
        public string ModelName { get; set; } = "";
        public double TotalInput { get; set; }
        public double TotalCache { get; set; }
        public double TotalOutput { get; set; }
        public double LatestInput { get; set; }
        public double LatestCache { get; set; }
        public double LatestOutput { get; set; }
        public double OrphanToolCount { get; set; }
        public double ToolCount { get; set; }
        public int ErrorStepCount { get; set; }
        public double ModelTimeMs { get; set; }
        public double TimedOutputTokens { get; set; }
        public double GenerationTimeMs { get; set; }
        public List<double> Ttfts { get; set; } = new();
        public List<(double Start, double End)> ToolIntervals { get; set; } = new();

        public CompactPrefixState Clone() => new()
        {
            CompletedTurnCount = CompletedTurnCount,
            StepCount = StepCount,
            ModelName = ModelName,
            TotalInput = TotalInput,
            TotalCache = TotalCache,
            TotalOutput = TotalOutput,
            LatestInput = LatestInput,
            LatestCache = LatestCache,
            LatestOutput = LatestOutput,
            OrphanToolCount = OrphanToolCount,
            ToolCount = ToolCount,
            ErrorStepCount = ErrorStepCount,
            ModelTimeMs = ModelTimeMs,
            TimedOutputTokens = TimedOutputTokens,
            GenerationTimeMs = GenerationTimeMs,
            Ttfts = new List<double>(Ttfts),
            ToolIntervals = new List<(double Start, double End)>(ToolIntervals),
        };
    }

    private sealed class CompactCacheEntry
    {
        public required string Key { get; init; }
        public required string TranscriptStamp { get; init; }
        public required string DbStamp { get; init; }
        public required string HookStamp { get; init; }
        public long PrefixEndOffset { get; init; }
        public required byte[] PrefixTailSample { get; init; }
        public bool PrefixHadDb { get; init; }
        public required CompactPrefixState Prefix { get; init; }
        public required string ModelName { get; init; }
        public int HookEventsCount { get; init; }
        public required JsonObject ContextWindow { get; init; }
        public required JsonObject Telemetry { get; init; }
        public JsonObject? RawLastTurn { get; init; }
        public required List<ProgressReader.TranscriptStep> LastTurnSteps { get; init; }
        public required List<JsonObject> Requests { get; init; }
        public DatabaseValue? DatabaseValue { get; init; }
    }

    private sealed class FullCacheEntry
    {
        public required string Key { get; init; }
        public required string TranscriptStamp { get; init; }
        public required string DbStamp { get; init; }
        public required string HookStamp { get; init; }
        public required string ModelName { get; init; }
        public int HookEventsCount { get; init; }
        public required JsonObject ContextWindow { get; init; }
        public required JsonObject Telemetry { get; init; }
        public required JsonArray RawTurns { get; init; }
        public required List<ProgressReader.TranscriptStep> LastTurnSteps { get; init; }
        public required List<JsonObject> Requests { get; init; }
        public required JsonArray Errors { get; init; }
        public DatabaseValue? DatabaseValue { get; init; }
    }

    private sealed class TurnState
    {
        public required JsonObject Node { get; init; }
        public double? CompletedAtMs { get; set; }
        public double InputTokens { get; set; }
        public double CacheReadTokens { get; set; }
        public double OutputTokens { get; set; }
        public double ContextTokens { get; set; }
        public int StepCount { get; set; }
    }

    private static string TranscriptPath(string conversationId, string appDataDir) =>
        Path.Combine(appDataDir, "brain", conversationId, ".system_generated", "logs", "transcript.jsonl");

    /// <summary>文件的修改时间（毫秒）；文件不存在时抛异常（.NET 对不存在的文件不会报错而是返回 1601 年，这里显式检查）。</summary>
    private static double LastWriteMs(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists) throw new FileNotFoundException("对话记录文件不存在", path);
        return (info.LastWriteTimeUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
    }

    private static string FileStamp(string path) => FileStampAndLength(path).Stamp;

    private static (string Stamp, long Length) FileStampAndLength(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return ("", 0);
            long ms = (long)(info.LastWriteTimeUtc - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
            return (ms + ":" + info.Length, info.Length);
        }
        catch
        {
            return ("", 0);
        }
    }

    private static byte[] ReadTailSample(string path, long endOffset)
    {
        if (endOffset <= 0) return Array.Empty<byte>();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int sampleLen = (int)Math.Min(TailSampleLength, Math.Min(endOffset, stream.Length));
            if (sampleLen <= 0) return Array.Empty<byte>();
            stream.Seek(endOffset - sampleLen, SeekOrigin.Begin);
            var sample = new byte[sampleLen];
            int total = 0;
            while (total < sampleLen)
            {
                int n = stream.Read(sample, total, sampleLen - total);
                if (n <= 0) break;
                total += n;
            }
            return total == sampleLen ? sample : Array.Empty<byte>();
        }
        catch
        {
            return Array.Empty<byte>();
        }
    }

    private static bool VerifyTailSample(string path, long endOffset, byte[] expected)
    {
        if (endOffset <= 0 || expected.Length == 0) return false;
        byte[] actual = ReadTailSample(path, endOffset);
        return actual.Length == expected.Length && actual.AsSpan().SequenceEqual(expected);
    }

    /// <summary>
    /// 流式按 UTF-8 字节逐行读取 JSONL，精准报告每行起始字节偏移，且绝不把整个文件读成超大 UTF-16 string。
    /// 回调返回 false 时立刻中止读取。
    /// </summary>
    private static void ReadUtf8Lines(string path, long startOffset, Func<ReadOnlyMemory<byte>, long, bool> onLine)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 16384);
            if (startOffset > 0)
            {
                if (startOffset > stream.Length) return;
                stream.Seek(startOffset, SeekOrigin.Begin);
            }

            var chunk = new byte[16384];
            var lineBuf = new MemoryStream(4096);
            long currentOffset = startOffset;
            long lineStartOffset = startOffset;
            bool firstChunkAtZero = startOffset == 0;

            bool EmitLine()
            {
                int len = (int)lineBuf.Length;
                if (len >= 2)
                {
                    byte[] raw = lineBuf.GetBuffer();
                    int s = 0, e = len - 1;
                    while (s <= e && IsAsciiWhitespace(raw[s])) s++;
                    while (e >= s && IsAsciiWhitespace(raw[e])) e--;
                    if (e - s >= 1 && raw[s] == (byte)'{' && raw[e] == (byte)'}')
                    {
                        if (!onLine(raw.AsMemory(s, e - s + 1), lineStartOffset))
                            return false;
                    }
                }
                if (lineBuf.Capacity > 262_144)
                {
                    lineBuf.Dispose();
                    lineBuf = new MemoryStream(4096);
                }
                else
                {
                    lineBuf.SetLength(0);
                }
                return true;
            }

            try
            {
                int read;
                while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
                {
                    int i = 0;
                    if (firstChunkAtZero)
                    {
                        firstChunkAtZero = false;
                        if (read >= 3 && chunk[0] == 0xEF && chunk[1] == 0xBB && chunk[2] == 0xBF)
                        {
                            i = 3;
                            currentOffset += 3;
                            lineStartOffset = currentOffset;
                        }
                    }

                    while (i < read)
                    {
                        int nl = Array.IndexOf(chunk, (byte)'\n', i, read - i);
                        if (nl < 0)
                        {
                            lineBuf.Write(chunk, i, read - i);
                            currentOffset += read - i;
                            break;
                        }
                        if (nl > i) lineBuf.Write(chunk, i, nl - i);
                        currentOffset += (nl - i) + 1;
                        if (!EmitLine()) return;
                        lineStartOffset = currentOffset;
                        i = nl + 1;
                    }
                }

                if (lineBuf.Length > 0) EmitLine();
            }
            finally
            {
                lineBuf.Dispose();
            }
        }
        catch
        {
            // 文件不可读或已删除，按空处理
        }
    }

    private static void ReadUtf8Lines(string path, long startOffset, Action<ReadOnlyMemory<byte>, long> onLine) =>
        ReadUtf8Lines(path, startOffset, (line, offset) => { onLine(line, offset); return true; });

    private static bool IsAsciiWhitespace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n';

    /// <summary>流式读取第一条 USER_INPUT 的标题后立刻停止，避免为取标题把几十 MB 的对话全读进内存。</summary>
    private static string ReadFirstUserPrompt(string path)
    {
        string title = "会话";
        ReadUtf8Lines(path, 0, (utf8Line, _) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(utf8Line);
                JsonElement root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("type", out var typeEl)
                    && typeEl.ValueKind == JsonValueKind.String
                    && typeEl.GetString() == "USER_INPUT")
                {
                    string? content = root.TryGetProperty("content", out var contentEl) && contentEl.ValueKind == JsonValueKind.String
                        ? contentEl.GetString()
                        : null;
                    title = Js.Slice(CleanPrompt(content).Split('\n')[0], 0, 60);
                    return false;
                }
            }
            catch (JsonException)
            {
                // 跳过残缺行
            }
            return true;
        });
        return title;
    }

    /// <summary>流式统计 JSONL 有效对象行数，零对象驻留。</summary>
    private static int CountJsonLines(string path)
    {
        int count = 0;
        ReadUtf8Lines(path, 0, (utf8Line, _) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(utf8Line);
                if (doc.RootElement.ValueKind == JsonValueKind.Object) count++;
            }
            catch (JsonException)
            {
                // 跳过残缺行
            }
        });
        return count;
    }

    /// <summary>流式逐行读取 JSON Lines；空行和解析不了的行跳过，解析后立即释放 JsonDocument。</summary>
    private static List<ProgressReader.TranscriptStep> ReadLines(string path)
    {
        var steps = new List<ProgressReader.TranscriptStep>();
        ReadUtf8Lines(path, 0, (utf8Line, _) =>
        {
            try
            {
                using var doc = JsonDocument.Parse(utf8Line);
                steps.Add(ProgressReader.TranscriptStep.FromJson(doc.RootElement));
            }
            catch (JsonException)
            {
                // 残缺的行，跳过
            }
        });
        return steps;
    }

    /// <summary>取用户这一轮真正输入的文字（去掉 &lt;USER_REQUEST&gt; 包装）；没有文字时记为"会话"。</summary>
    private static string CleanPrompt(string? content)
    {
        string raw = content ?? "";
        Match request = UserRequest.Match(raw);
        return (request.Success ? Js.Trim(request.Groups[1].Value) : "") is { Length: > 0 } trimmed ? trimmed
            : Js.Trim(raw) is { Length: > 0 } plain ? plain
            : "会话";
    }

    private static double PositiveNumber(JsonNode? value)
    {
        double number = Js.Number(value);
        return double.IsFinite(number) && number > 0 ? number : 0;
    }

    private static double? Elapsed(double? start, double? end) =>
        start is { } from && end is { } to && double.IsFinite(from) && double.IsFinite(to) && to >= from ? to - from : null;

    private static double? MatchTime(string content, string label)
    {
        Match match = Regex.Match(content, label + @":\s*([^\r\n]+)");
        return match.Success ? Js.DateParse(match.Groups[1].Value) : null;
    }

    private static JsonNode? IndexNode(ProgressReader.TranscriptStep step) => step.StepIndexNode?.DeepClone();

    private static string IndexText(ProgressReader.TranscriptStep step) =>
        double.IsFinite(step.StepIndex) ? Js.NumberText(step.StepIndex) : "undefined";

    /// <summary>给一次工具调用归类（命令 / 文件读取 / 文件修改 / 搜索），返回工具调用记录里与分类相关的字段。</summary>
    private static JsonObject Classify(JsonElement call, int? maxDetailLength = null)
    {
        JsonNode? nameNode = call.ValueKind == JsonValueKind.Object && call.TryGetProperty("name", out var name) ? JsonSerializer.SerializeToNode(name, Js.Json) : null;
        string toolName = Js.Truthy(nameNode) ? Js.String(nameNode) : "tool";

        // 形如 "\"C:\\\\path\"" 的值其实是编码过的 JSON，解开再用
        var args = new JsonObject();
        if (call.ValueKind == JsonValueKind.Object && call.TryGetProperty("args", out var rawArgs) && rawArgs.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in rawArgs.EnumerateObject())
            {
                JsonNode? value = JsonSerializer.SerializeToNode(property.Value, Js.Json);
                if (value is JsonValue text && text.TryGetValue(out string? encoded)
                    && encoded.Length >= 2 && encoded[0] == '"' && encoded[^1] == '"'
                    && !encoded.AsSpan().ContainsAny('\r', '\n'))
                {
                    try
                    {
                        value = JsonNode.Parse(encoded) ?? value;
                    }
                    catch (JsonException)
                    {
                        // 不是合法 JSON，保持原值
                    }
                    catch (InvalidOperationException)
                    {
                        // 不是合法 JSON，保持原值
                    }
                }
                args[property.Name] = value;
            }
        }

        JsonNode? FirstTruthyArg(params string[] names)
        {
            foreach (string name in names)
            {
                if (args.TryGetPropertyValue(name, out var value) && Js.Truthy(value)) return value;
            }
            return null;
        }

        JsonNode? pathValue = FirstTruthyArg("Path", "AbsolutePath", "DirectoryPath", "TargetFile");
        string path = pathValue is null ? "" : Js.String(pathValue);
        string file = PosixBasename(path.Replace('\\', '/'));
        string groupKey = "other", groupLabel = "工具调用";
        JsonNode? itemLabel = toolName;
        if (CommandNames.IsMatch(toolName))
        {
            groupKey = "commands";
            groupLabel = "命令";
            itemLabel = FirstTruthyArg("toolSummary", "CommandLine") ?? toolName;
        }
        else if (ReadNames.IsMatch(toolName) || EditNames.IsMatch(toolName))
        {
            groupKey = ReadNames.IsMatch(toolName) ? "reads" : "edits";
            groupLabel = ReadNames.IsMatch(toolName) ? "文件读取" : "文件修改";
            itemLabel = file.Length > 0 ? file : toolName;
        }
        else if (SearchNames.IsMatch(toolName))
        {
            groupKey = "searches";
            groupLabel = "搜索";
            itemLabel = FirstTruthyArg("query", "Query", "Pattern") ?? toolName;
        }

        JsonNode? detailTitle = FirstTruthyArg("CommandLine")
            ?? (path.Length > 0 ? path : args.ToJsonString(Js.Json));
        if (maxDetailLength is int limit && detailTitle is JsonValue detailVal && detailVal.TryGetValue(out string? detailText) && detailText.Length > limit)
            detailTitle = Js.Slice(detailText, 0, limit);
        return new JsonObject
        {
            ["groupKey"] = groupKey,
            ["groupLabel"] = groupLabel,
            ["itemLabel"] = Js.String(itemLabel),
            ["detailTitle"] = detailTitle?.DeepClone(),
            ["toolName"] = toolName,
        };
    }

    /// <summary>Node 的 path.posix.basename：最后一个路径段。</summary>
    private static string PosixBasename(string path)
    {
        if (path.Length == 0) return "";
        string trimmed = path.TrimEnd('/');
        if (trimmed.Length == 0) return "/";
        int separator = trimmed.LastIndexOf('/');
        return separator >= 0 ? trimmed[(separator + 1)..] : trimmed;
    }
}
