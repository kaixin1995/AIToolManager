using System.Globalization;
using System.Text.Json;
using Core.Common.Io;
using Core.Common.Logging;

namespace Core.Accounts.AiToolSync;

public sealed record LocalGoogleRequestSample(
    string EventKey,
    string ConversationId,
    string Model,
    string Status,
    string ErrorMessage,
    int InputTokens,
    int CachedTokens,
    int OutputTokens,
    int FirstTokenLatencyMs,
    int TotalDurationMs,
    DateTimeOffset RequestedAtUtc);

public sealed class GoogleUsageCursorState
{
    public List<string> UploadedEventKeys { get; set; } = new();
    public List<SyncUsageEntryDto> PendingEntries { get; set; } = new();
    public DateTimeOffset CollectorWatermarkUtc { get; set; }
}

/// <summary>
/// 本机 Antigravity (Google) 调用日志增量采集与离线待传队列：
/// 仅采集通过 AI-Tool 切号激活之后产生的新请求，结合 GoogleAiToolSwitchService 时间线精准归属到 AI-Tool GoogleAccount.Id & LinkedSiteId。
/// </summary>
public sealed class GoogleUsageCollector
{
    private const int MaxRememberedEventKeys = 20000;
    private const int MaxPendingEntries = 5000;

    private static readonly JsonSerializerOptions CursorJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _cursorPath;
    private readonly GoogleAiToolSwitchService _switcher;
    private readonly Func<DateTimeOffset, bool, IReadOnlyList<LocalGoogleRequestSample>> _sampleSource;
    private readonly object _gate = new();
    private GoogleUsageCursorState _state = new();
    private HashSet<string> _uploadedSet = new(StringComparer.Ordinal);
    private int _pendingCount;

    public GoogleUsageCollector(
        string dataDirectory,
        GoogleAiToolSwitchService switcher,
        Func<DateTimeOffset, IReadOnlyList<LocalGoogleRequestSample>> sampleSource)
        : this(dataDirectory, switcher, (since, _) => sampleSource(since))
    {
    }

    public GoogleUsageCollector(
        string dataDirectory,
        GoogleAiToolSwitchService switcher,
        Func<DateTimeOffset, bool, IReadOnlyList<LocalGoogleRequestSample>> sampleSource)
    {
        _switcher = switcher;
        _sampleSource = sampleSource;
        _cursorPath = Path.Combine(dataDirectory, "google-usage-cursor.json");
        LoadState();
    }

    /// <summary>无锁原子读取待上传条数，绝不因后台采集扫描本机 Antigravity SQLite 持有 _gate 而拖死 UI 线程。</summary>
    public int PendingCount => Volatile.Read(ref _pendingCount);

    public CodexCollectionResult CollectNewEvents(bool forceRefresh = false)
    {
        lock (_gate)
        {
            var latest = _switcher.GetLatestTimelineEntry();
            // 尚未通过 AI-Tool 切过 Antigravity 账号时，不主动采集历史本地会话
            if (latest is null)
                return new CodexCollectionResult(0, _state.PendingEntries.Count);

            DateTimeOffset minTimestampUtc = _state.CollectorWatermarkUtc;
            bool dirty = false;
            if (minTimestampUtc == default)
            {
                minTimestampUtc = latest.SwitchedAtUtc.AddMinutes(-1);
                _state.CollectorWatermarkUtc = minTimestampUtc;
                dirty = true;
            }

            IReadOnlyList<LocalGoogleRequestSample> samples;
            try
            {
                samples = _sampleSource(minTimestampUtc, forceRefresh);
            }
            catch (Exception ex)
            {
                AppLog.Debug($"[google-usage] 读取本机 Antigravity 会话样本跳过：{ex.Message}");
                return new CodexCollectionResult(0, _state.PendingEntries.Count);
            }

            var pendingKeys = new HashSet<string>(_state.PendingEntries.Select(e => e.EventKey), StringComparer.Ordinal);
            int added = 0;

            foreach (var s in samples)
            {
                if (string.IsNullOrWhiteSpace(s.EventKey)) continue;
                if (s.RequestedAtUtc < minTimestampUtc) continue;
                if (_uploadedSet.Contains(s.EventKey) || !pendingKeys.Add(s.EventKey)) continue;

                var resolved = _switcher.ResolveAccountAt(s.RequestedAtUtc);
                if (resolved is null || string.IsNullOrWhiteSpace(resolved.AiToolAccountId))
                    continue;

                int total = Math.Max(0, s.InputTokens) + Math.Max(0, s.CachedTokens) + Math.Max(0, s.OutputTokens);
                _state.PendingEntries.Add(new SyncUsageEntryDto
                {
                    EventKey = s.EventKey,
                    AccountId = resolved.AiToolAccountId,
                    LinkedSiteId = resolved.LinkedSiteId,
                    SessionId = s.ConversationId,
                    Model = string.IsNullOrWhiteSpace(s.Model) ? "antigravity" : s.Model,
                    Status = string.Equals(s.Status, "fail", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(s.Status, "error", StringComparison.OrdinalIgnoreCase) ? "fail" : "success",
                    ErrorMessage = s.ErrorMessage ?? "",
                    InputTokens = Math.Max(0, s.InputTokens),
                    CachedTokens = Math.Max(0, s.CachedTokens),
                    OutputTokens = Math.Max(0, s.OutputTokens),
                    TotalTokens = total,
                    IsStreaming = true,
                    FirstTokenLatencyMs = Math.Max(0, s.FirstTokenLatencyMs),
                    TotalDurationMs = Math.Max(0, s.TotalDurationMs),
                    RequestedAt = s.RequestedAtUtc.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture),
                });
                added++;
                dirty = true;
            }

            if (_state.PendingEntries.Count > MaxPendingEntries)
            {
                _state.PendingEntries.RemoveRange(0, _state.PendingEntries.Count - MaxPendingEntries);
                dirty = true;
            }

            Volatile.Write(ref _pendingCount, _state.PendingEntries.Count);

            if (dirty)
                SaveStateLocked();

            return new CodexCollectionResult(added, _state.PendingEntries.Count);
        }
    }

    public List<SyncUsageEntryDto> PeekPendingBatch(int batchSize = 100)
    {
        lock (_gate) return _state.PendingEntries.Take(Math.Clamp(batchSize, 1, 500)).ToList();
    }

    public void AcknowledgeUploaded(IEnumerable<string> eventKeys)
    {
        lock (_gate)
        {
            var done = new HashSet<string>(eventKeys, StringComparer.Ordinal);
            if (done.Count == 0) return;

            _state.PendingEntries.RemoveAll(e => done.Contains(e.EventKey));
            Volatile.Write(ref _pendingCount, _state.PendingEntries.Count);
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

    private void LoadState()
    {
        lock (_gate)
        {
            _state = new GoogleUsageCursorState();
            _uploadedSet = new HashSet<string>(StringComparer.Ordinal);
            Volatile.Write(ref _pendingCount, 0);
            if (!File.Exists(_cursorPath)) return;
            try
            {
                var loaded = JsonSerializer.Deserialize<GoogleUsageCursorState>(File.ReadAllText(_cursorPath), CursorJson);
                if (loaded is not null)
                {
                    _state = loaded;
                    _state.UploadedEventKeys ??= new List<string>();
                    _state.PendingEntries ??= new List<SyncUsageEntryDto>();
                    _uploadedSet = new HashSet<string>(_state.UploadedEventKeys, StringComparer.Ordinal);
                    Volatile.Write(ref _pendingCount, _state.PendingEntries.Count);
                }
            }
            catch { /* ignore */ }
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
            AppLog.Warn($"[google-usage] 保存 Antigravity 采集游标失败：{ex.Message}");
        }
    }
}
