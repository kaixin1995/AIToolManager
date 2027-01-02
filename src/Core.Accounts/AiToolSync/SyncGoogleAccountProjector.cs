using Core.Accounts.Models;

namespace Core.Accounts.AiToolSync;

/// <summary>
/// 将 AI-Tool 云端 Antigravity (Google) 账号快照投影为统一的本地 <see cref="Account"/> 模型，
/// 确保仪表盘算力池、最优账号推荐与当前生效卡片在 AI-Tool 模式下始终展示实时云端配额而非陈旧本地缓存。
/// </summary>
public static class SyncGoogleAccountProjector
{
    public static List<QuotaGroup> BuildQuotaGroups(
        IReadOnlyList<SyncQuotaWindowDto>? windows,
        string? lastCheckedAt = null)
    {
        var groups = new List<QuotaGroup>();
        if (windows is null || windows.Count == 0) return groups;

        long? observedAt = TryParseUnixSeconds(lastCheckedAt);

        SyncQuotaWindowDto? Find(params string[] ids)
        {
            foreach (var id in ids)
            {
                var hit = windows.FirstOrDefault(w => string.Equals(w.Id, id, StringComparison.OrdinalIgnoreCase));
                if (hit is not null && hit.UsedPercent.HasValue) return hit;
            }
            return null;
        }

        static QuotaBucket? ToBucket(SyncQuotaWindowDto? win, string bucketId, string windowKind, long? obs)
        {
            if (win?.UsedPercent is not { } used) return null;
            double remaining = Math.Clamp((100.0 - used) / 100.0, 0.0, 1.0);
            return new QuotaBucket
            {
                BucketId = bucketId,
                Window = windowKind,
                RemainingFraction = remaining,
                ResetTime = win.ResetAtUtc ?? "",
                ObservedAt = obs,
            };
        }

        var g5h = ToBucket(Find("gemini-5h"), "gemini-5h", "5h", observedAt);
        var gWk = ToBucket(Find("gemini-weekly", "gemini"), "gemini-weekly", "weekly", observedAt);
        var geminiBuckets = new List<QuotaBucket>();
        if (g5h is not null) geminiBuckets.Add(g5h);
        if (gWk is not null) geminiBuckets.Add(gWk);
        if (geminiBuckets.Count > 0)
            groups.Add(new QuotaGroup { DisplayName = "Gemini Models", Buckets = geminiBuckets });

        var c5h = ToBucket(Find("claude-5h", "claude-gpt-oss"), "claude-5h", "5h", observedAt);
        var cWk = ToBucket(Find("claude-weekly", "claude-gpt-oss"), "claude-weekly", "weekly", observedAt);
        var claudeBuckets = new List<QuotaBucket>();
        if (c5h is not null) claudeBuckets.Add(c5h);
        if (cWk is not null) claudeBuckets.Add(cWk);
        if (claudeBuckets.Count > 0)
            groups.Add(new QuotaGroup { DisplayName = "Claude & GPT", Buckets = claudeBuckets });

        return groups;
    }

    public static Account ToAccount(SyncGoogleAccountDto dto, Account? existingLocal = null, bool useDtoId = false)
    {
        var acc = existingLocal is not null ? existingLocal.DeepClone() : new Account();
        acc.Id = useDtoId || existingLocal is null ? dto.Id : existingLocal.Id;
        acc.Email = !string.IsNullOrWhiteSpace(dto.Email) ? dto.Email.Trim() : (existingLocal?.Email ?? "");
        acc.Name = !string.IsNullOrWhiteSpace(dto.DisplayName)
            ? dto.DisplayName.Trim()
            : (!string.IsNullOrWhiteSpace(existingLocal?.Name) ? existingLocal!.Name : (acc.Email.Length > 0 ? acc.Email : dto.Id));
        if (!string.IsNullOrWhiteSpace(dto.SubscriptionTier))
            acc.SubscriptionTier = SubscriptionTier.Resolve(dto.SubscriptionTier);
        else if (string.IsNullOrWhiteSpace(acc.SubscriptionTier))
            acc.SubscriptionTier = "FREE";

        acc.Disabled = dto.DisabledByUpstream || dto.RequiresReauth;
        acc.Forbidden = dto.DisabledByUpstream;
        acc.DisabledReason = dto.DisabledByUpstream ? "上游封禁"
            : dto.RequiresReauth ? "需重授权"
            : null;

        var liveGroups = BuildQuotaGroups(dto.Windows, dto.LastQuotaCheckedAt);
        if (liveGroups.Count > 0)
            acc.QuotaGroups = liveGroups;

        return acc;
    }

    public static (int Gemini5hPct, int GeminiWeeklyPct, int ClaudePct) ExtractRemainingPcts(SyncGoogleAccountDto dto)
    {
        static int RemainingOf(IReadOnlyList<SyncQuotaWindowDto>? list, params string[] ids)
        {
            if (list is null) return -1;
            foreach (var id in ids)
            {
                var hit = list.FirstOrDefault(w => string.Equals(w.Id, id, StringComparison.OrdinalIgnoreCase));
                if (hit?.UsedPercent is { } used)
                    return (int)Math.Clamp(Math.Round(100.0 - used), 0, 100);
            }
            return -1;
        }

        int g5h = RemainingOf(dto.Windows, "gemini-5h");
        int gWk = RemainingOf(dto.Windows, "gemini-weekly", "gemini");
        int claude = RemainingOf(dto.Windows, "claude-5h", "claude-weekly", "claude-gpt-oss");
        return (g5h, gWk, claude);
    }

    private static long? TryParseUnixSeconds(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return DateTimeOffset.TryParse(raw.Trim(), out var dt) ? dt.ToUnixTimeSeconds() : null;
    }
}
