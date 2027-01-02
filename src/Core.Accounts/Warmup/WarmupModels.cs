using Core.Accounts.AiToolSync;
using Core.Accounts.Models;

namespace Core.Accounts.Warmup;

public enum WarmupProviderKind
{
    Antigravity,
    Codex,
}

public enum WarmupTriggerReason
{
    WeeklyReset,
    FiveHourReset,
    IntervalPolling,
    ScheduledTime,
    ManualSingle,
    ManualRound,
}

public static class WarmupTriggerLabels
{
    public static string ToDisplay(WarmupTriggerReason reason) => reason switch
    {
        WarmupTriggerReason.WeeklyReset => "周限额重置",
        WarmupTriggerReason.FiveHourReset => "5H 限额重置",
        WarmupTriggerReason.IntervalPolling => "周期轮询",
        WarmupTriggerReason.ScheduledTime => "定时任务",
        WarmupTriggerReason.ManualSingle => "手动单测",
        WarmupTriggerReason.ManualRound => "手动整轮",
        _ => reason.ToString(),
    };
}

public sealed record WarmupPoolSnapshot(
    string PoolKey,
    bool HasWeeklyData,
    int? WeeklyRemainingPct,
    DateTimeOffset? WeeklyResetUtc,
    bool HasFiveHourData,
    int? FiveHourRemainingPct,
    DateTimeOffset? FiveHourResetUtc);

public sealed class WarmupAccountCandidate
{
    public required string Id { get; init; }
    public required WarmupProviderKind Provider { get; init; }
    public required string DisplayName { get; init; }
    public string Email { get; init; } = "";
    public string PlanTier { get; init; } = "";
    public bool IsAiToolManaged { get; init; }
    public bool IsProxyActiveInAiTool { get; init; }
    public bool IsLeasedByOtherDevice { get; init; }
    public bool IsHealthy { get; init; } = true;
    public string StatusNote { get; init; } = "正常";
    public string DeviceProfileFingerprint { get; init; } = "";
    public string? MachineId { get; init; }
    public string? ProjectId { get; init; }
    public WarmupPoolSnapshot GeminiPool { get; init; } = new("gemini", false, null, null, false, null, null);
    public WarmupPoolSnapshot ThirdPartyPool { get; init; } = new("claude", false, null, null, false, null, null);

    public string StateKey => $"{Provider.ToString().ToLowerInvariant()}:{Id}";

    public WarmupPoolSnapshot GetPoolSnapshot(string? targetModel)
    {
        var m = (targetModel ?? "").Trim().ToLowerInvariant();
        bool isThirdParty = m.StartsWith("claude", StringComparison.Ordinal)
            || m.StartsWith("gpt", StringComparison.Ordinal)
            || m.Contains("oss", StringComparison.Ordinal);
        if (isThirdParty && (ThirdPartyPool.HasWeeklyData || ThirdPartyPool.HasFiveHourData))
            return ThirdPartyPool;
        return GeminiPool;
    }

    public static WarmupAccountCandidate FromLocalAccount(Account account)
    {
        var gemini = ExtractLocalPool(account, "gemini", isThirdParty: false);
        var claude = ExtractLocalPool(account, "claude", isThirdParty: true);
        bool healthy = !account.Disabled && !account.Forbidden && !account.IsValidationBlocked && !account.IsBanned;
        string statusNote = account.IsBanned ? "已封禁"
            : account.IsOauthInvalid ? "OAuth 失效"
            : account.Forbidden ? "403 冻结"
            : account.IsValidationBlocked ? "验证锁"
            : account.Disabled ? "已停用"
            : "正常";

        return new WarmupAccountCandidate
        {
            Id = account.Id,
            Provider = WarmupProviderKind.Antigravity,
            DisplayName = account.DisplayName,
            Email = account.Email,
            PlanTier = (account.SubscriptionTier ?? "FREE").ToUpperInvariant(),
            IsAiToolManaged = false,
            IsProxyActiveInAiTool = false,
            IsHealthy = healthy,
            StatusNote = statusNote,
            DeviceProfileFingerprint = account.DeviceProfile?.MachineId is { Length: >= 8 } mid ? mid[..8] : "",
            MachineId = account.DeviceProfile?.MachineId,
            ProjectId = account.Token.ProjectId,
            GeminiPool = gemini,
            ThirdPartyPool = claude,
        };
    }

    public static WarmupAccountCandidate FromGoogleAiToolDto(SyncGoogleAccountDto dto, bool isLeasedByOtherDevice = false)
    {
        var gemini = ExtractAiToolPool(dto, "gemini", new[] { "gemini-weekly", "gemini" }, new[] { "gemini-5h" });
        var claude = ExtractAiToolPool(dto, "claude", new[] { "claude-gpt-oss", "claude-weekly" }, new[] { "claude-5h" });
        bool healthy = !dto.DisabledByUpstream && !dto.RequiresReauth && !dto.IsQuotaCooling;
        string statusNote = dto.DisabledByUpstream ? "上游封禁"
            : dto.RequiresReauth ? "需重授权"
            : dto.IsQuotaCooling ? "额度冷却"
            : isLeasedByOtherDevice ? "他机使用中"
            : dto.IsEnabled ? "代理池运行中"
            : "桌面可用";

        return new WarmupAccountCandidate
        {
            Id = dto.Id,
            Provider = WarmupProviderKind.Antigravity,
            DisplayName = string.IsNullOrWhiteSpace(dto.DisplayName) ? (dto.Email ?? dto.Id) : dto.DisplayName,
            Email = dto.Email ?? "",
            PlanTier = string.IsNullOrWhiteSpace(dto.SubscriptionTier) ? "ANTIGRAVITY" : dto.SubscriptionTier.Trim().ToUpperInvariant(),
            IsAiToolManaged = true,
            IsProxyActiveInAiTool = dto.IsEnabled,
            IsLeasedByOtherDevice = isLeasedByOtherDevice,
            IsHealthy = healthy,
            StatusNote = statusNote,
            DeviceProfileFingerprint = dto.DeviceProfileFingerprint ?? "",
            ProjectId = dto.ProjectId,
            GeminiPool = gemini,
            ThirdPartyPool = claude,
        };
    }

    private static WarmupPoolSnapshot ExtractLocalPool(Account account, string poolKey, bool isThirdParty)
    {
        var group = (account.QuotaGroups ?? new List<QuotaGroup>()).FirstOrDefault(g =>
        {
            var gname = g.DisplayName ?? "";
            bool isArgon = gname.Contains("argon", StringComparison.OrdinalIgnoreCase)
                || gname.Contains("neon", StringComparison.OrdinalIgnoreCase)
                || g.Buckets.Any(b => b.BucketId.Contains("argon", StringComparison.OrdinalIgnoreCase));
            if (isArgon) return false;

            bool group3p = gname.Contains("claude", StringComparison.OrdinalIgnoreCase)
                || gname.Contains("gpt", StringComparison.OrdinalIgnoreCase)
                || gname.Contains("3p", StringComparison.OrdinalIgnoreCase)
                || g.Buckets.Any(b => b.BucketId.Contains("3p", StringComparison.OrdinalIgnoreCase));
            return isThirdParty
                ? group3p
                : !group3p && (gname.Contains("gemini", StringComparison.OrdinalIgnoreCase)
                    || g.Buckets.Any(b => b.BucketId.Contains("gemini", StringComparison.OrdinalIgnoreCase)));
        });

        int? weeklyPct = null;
        DateTimeOffset? weeklyReset = null;
        int? fiveHPct = null;
        DateTimeOffset? fiveHReset = null;

        if (group is not null && group.Buckets.Count > 0)
        {
            var weeklyBucket = group.Buckets.FirstOrDefault(b =>
                b.Window.Contains("week", StringComparison.OrdinalIgnoreCase)
                || b.BucketId.Contains("week", StringComparison.OrdinalIgnoreCase)
                || b.Window.Contains("7d", StringComparison.OrdinalIgnoreCase)
                || b.BucketId.Contains("7d", StringComparison.OrdinalIgnoreCase));
            var fiveHBucket = group.Buckets.FirstOrDefault(b =>
                b.Window.Contains("5h", StringComparison.OrdinalIgnoreCase)
                || b.BucketId.Contains("5h", StringComparison.OrdinalIgnoreCase)
                || b.Window.Contains("hour", StringComparison.OrdinalIgnoreCase)
                || b.BucketId.Contains("hour", StringComparison.OrdinalIgnoreCase));

            if (weeklyBucket is not null)
            {
                weeklyPct = Math.Clamp(weeklyBucket.Percentage, 0, 100);
                weeklyReset = TryParseUtc(weeklyBucket.ResetTime);
            }
            if (fiveHBucket is not null)
            {
                fiveHPct = Math.Clamp(fiveHBucket.Percentage, 0, 100);
                fiveHReset = TryParseUtc(fiveHBucket.ResetTime);
            }
            if (weeklyBucket is null && fiveHBucket is null)
            {
                var first = group.Buckets[0];
                weeklyPct = Math.Clamp(first.Percentage, 0, 100);
                weeklyReset = TryParseUtc(first.ResetTime);
            }
        }
        else
        {
            var matched = (account.Models ?? new List<ModelQuota>()).Where(m =>
                isThirdParty
                    ? (m.Name.StartsWith("claude", StringComparison.OrdinalIgnoreCase)
                       || m.Name.StartsWith("gpt", StringComparison.OrdinalIgnoreCase))
                    : m.Name.StartsWith("gemini", StringComparison.OrdinalIgnoreCase)).ToList();
            if (matched.Count > 0)
            {
                weeklyPct = Math.Clamp(matched.Min(m => m.Percentage), 0, 100);
                weeklyReset = TryParseUtc(matched.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.ResetTime))?.ResetTime);
            }
        }

        return new WarmupPoolSnapshot(
            poolKey,
            weeklyPct.HasValue, weeklyPct, weeklyReset,
            fiveHPct.HasValue, fiveHPct, fiveHReset);
    }

    private static WarmupPoolSnapshot ExtractAiToolPool(
        SyncGoogleAccountDto dto, string poolKey, string[] weeklyIds, string[] fiveHIds)
    {
        var windows = dto.Windows ?? new List<SyncQuotaWindowDto>();
        SyncQuotaWindowDto? Find(string[] ids)
        {
            foreach (var id in ids)
            {
                var hit = windows.FirstOrDefault(w => string.Equals(w.Id, id, StringComparison.OrdinalIgnoreCase));
                if (hit is not null) return hit;
            }
            return null;
        }

        var w = Find(weeklyIds);
        var h = Find(fiveHIds);

        static int? Remaining(SyncQuotaWindowDto? win)
            => win?.UsedPercent is { } used ? Math.Clamp((int)Math.Round(100.0 - used), 0, 100) : null;

        return new WarmupPoolSnapshot(
            poolKey,
            w?.UsedPercent.HasValue == true, Remaining(w), TryParseUtc(w?.ResetAtUtc),
            h?.UsedPercent.HasValue == true, Remaining(h), TryParseUtc(h?.ResetAtUtc));
    }

    private static DateTimeOffset? TryParseUtc(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTimeOffset.TryParse(raw.Trim(), out var parsed) ? parsed.ToUniversalTime() : null;
    }
}

public sealed record WarmupExecutionResult(
    bool Success,
    string Prompt,
    string ResponsePreview,
    long DurationMs,
    int? ExitCode,
    string? ErrorMessage,
    string? ProfileDirectory = null,
    bool UsedIsolatedCredentials = true);

public sealed class WarmupAccountTrackState
{
    public bool HasBaseline { get; set; }
    public DateTimeOffset? LastWeeklyResetUtc { get; set; }
    public DateTimeOffset? LastFiveHourResetUtc { get; set; }
    public int? LastWeeklyRemainingPct { get; set; }
    public int? LastFiveHourRemainingPct { get; set; }
    public DateTimeOffset? LastWarmupUtc { get; set; }
    public bool? LastWarmupSuccess { get; set; }
    public string? LastWarmupModel { get; set; }
    public string? LastWarmupError { get; set; }
    public string? LastTriggerReason { get; set; }
    public int TotalSuccessCount { get; set; }
    public int TotalFailureCount { get; set; }
}

public sealed class WarmupHistoryEntry
{
    public DateTimeOffset TimestampUtc { get; set; }
    public string Provider { get; set; } = nameof(WarmupProviderKind.Antigravity);
    public string AccountId { get; set; } = "";
    public string AccountDisplayName { get; set; } = "";
    public string Email { get; set; } = "";
    public string TriggerReason { get; set; } = "";
    public string Model { get; set; } = "";
    public string Prompt { get; set; } = "";
    public bool Success { get; set; }
    public long DurationMs { get; set; }
    public string ResponsePreview { get; set; } = "";
    public string ErrorMessage { get; set; } = "";
}

public sealed class WarmupPersistedState
{
    public int Version { get; set; } = 1;
    public DateTimeOffset? NextIntervalRunUtc { get; set; }
    public string? LastScheduledSlotKey { get; set; }
    public DateTimeOffset? LastRoundRunUtc { get; set; }
    public Dictionary<string, WarmupAccountTrackState> Accounts { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public List<WarmupHistoryEntry> History { get; set; } = new();
}

public sealed record WarmupSchedulerStatus(
    bool IsEnabled,
    bool IsRunning,
    bool IsExecuting,
    string CurrentAccountLabel,
    DateTimeOffset? LastTickUtc,
    DateTimeOffset? NextIntervalRunUtc,
    DateTimeOffset? LastRoundRunUtc,
    string LastSummary,
    int TotalSuccessCount,
    int TotalFailureCount);

public sealed record InteractiveCliLaunchSpec(
    string ExecutablePath,
    string Arguments,
    string WorkingDirectory,
    string WindowTitle,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    string ProfileDirectory,
    string AccountLabel);
