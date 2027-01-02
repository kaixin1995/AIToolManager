using System.Globalization;
using Core.Common.Config;

namespace Core.Accounts.Warmup;

/// <summary>
/// 纯函数唤醒策略评估器：账号范围筛选、周/5H 重置边界判定、冷却防死循环、周期抖动与固定定时槽匹配。
/// </summary>
public static class WarmupPolicyEvaluator
{
    private static readonly TimeSpan ResetShiftThreshold = TimeSpan.FromMinutes(10);

    public static bool IsAccountEligibleByScope(
        WarmupAccountCandidate candidate,
        string? scope,
        IReadOnlyCollection<string>? selectedIds)
    {
        if (!candidate.IsHealthy) return false;

        var norm = scope?.Trim().ToLowerInvariant();
        return norm switch
        {
            AntigravityWarmupConfig.ScopeAll => true,
            AntigravityWarmupConfig.ScopeSelected => selectedIds is not null
                && selectedIds.Any(id => string.Equals(id, candidate.Id, StringComparison.OrdinalIgnoreCase)),
            _ => !candidate.IsAiToolManaged || (!candidate.IsProxyActiveInAiTool && !candidate.IsLeasedByOtherDevice),
        };
    }

    public static bool IsPoolResetOrFull(WarmupPoolSnapshot snapshot)
    {
        if (snapshot.HasWeeklyData && snapshot.WeeklyRemainingPct is { } wp)
            return wp >= 99;
        if (snapshot.HasFiveHourData && snapshot.FiveHourRemainingPct is { } hp)
            return hp >= 99;
        return false;
    }

    /// <summary>
    /// 检测配额是否刚完成周限额/5H 限额重置。
    /// 首次观测只建立基线，不立刻触发突发请求；命中冷却窗口时同样不重复触发。
    /// </summary>
    public static WarmupTriggerReason? EvaluateQuotaResetTrigger(
        WarmupPoolSnapshot snapshot,
        WarmupAccountTrackState state,
        AntigravityWarmupConfig config,
        DateTimeOffset nowUtc,
        out bool baselineChanged)
    {
        baselineChanged = false;
        if (!snapshot.HasWeeklyData && !snapshot.HasFiveHourData)
            return null;

        bool firstObservation = !state.HasBaseline;
        bool inCooldown = state.LastWarmupUtc is { } lastWarm
            && (nowUtc - lastWarm) < TimeSpan.FromMinutes(Math.Max(5, config.CooldownMinutes));

        WarmupTriggerReason? triggered = null;

        if (!firstObservation && !inCooldown)
        {
            if (config.TriggerOnWeeklyReset && IsWindowReset(
                    snapshot.HasWeeklyData, snapshot.WeeklyRemainingPct, snapshot.WeeklyResetUtc,
                    state.LastWeeklyRemainingPct, state.LastWeeklyResetUtc, state.LastWarmupUtc, nowUtc))
            {
                triggered = WarmupTriggerReason.WeeklyReset;
            }
            else if (config.TriggerOnFiveHourReset && IsWindowReset(
                    snapshot.HasFiveHourData, snapshot.FiveHourRemainingPct, snapshot.FiveHourResetUtc,
                    state.LastFiveHourRemainingPct, state.LastFiveHourResetUtc, state.LastWarmupUtc, nowUtc))
            {
                triggered = WarmupTriggerReason.FiveHourReset;
            }
        }

        // 更新观测基线
        if (firstObservation)
        {
            state.HasBaseline = true;
            baselineChanged = true;
        }

        if (snapshot.HasWeeklyData)
        {
            if (state.LastWeeklyRemainingPct != snapshot.WeeklyRemainingPct)
            {
                state.LastWeeklyRemainingPct = snapshot.WeeklyRemainingPct;
                baselineChanged = true;
            }
            if (ResetTimeChanged(state.LastWeeklyResetUtc, snapshot.WeeklyResetUtc))
            {
                state.LastWeeklyResetUtc = snapshot.WeeklyResetUtc;
                baselineChanged = true;
            }
        }

        if (snapshot.HasFiveHourData)
        {
            if (state.LastFiveHourRemainingPct != snapshot.FiveHourRemainingPct)
            {
                state.LastFiveHourRemainingPct = snapshot.FiveHourRemainingPct;
                baselineChanged = true;
            }
            if (ResetTimeChanged(state.LastFiveHourResetUtc, snapshot.FiveHourResetUtc))
            {
                state.LastFiveHourResetUtc = snapshot.FiveHourResetUtc;
                baselineChanged = true;
            }
        }

        return triggered;
    }

    private static bool IsWindowReset(
        bool hasData,
        int? currPct,
        DateTimeOffset? currReset,
        int? prevPct,
        DateTimeOffset? prevReset,
        DateTimeOffset? lastWarmupUtc,
        DateTimeOffset nowUtc)
    {
        if (!hasData || currPct is not { } pct)
            return false;

        // 1. resetTime 明显前移且当前额度恢复满额（>=95%）
        if (currReset is { } cr && prevReset is { } pr
            && (cr - pr) > ResetShiftThreshold
            && pct >= 95)
        {
            return true;
        }

        // 2. 额度从明显低于满额（<95%）跳升至 >=98%
        if (prevPct is { } pp && pp < 95 && pct >= 98 && (pct - pp) >= 4)
            return true;

        // 3. 之前观测到的 resetTime 已过去且当前满额 >=98%，并且上次唤醒早于该 resetTime
        if (prevReset is { } oldReset && oldReset <= nowUtc && pct >= 98
            && (lastWarmupUtc is null || lastWarmupUtc < oldReset))
        {
            return true;
        }

        return false;
    }

    private static bool ResetTimeChanged(DateTimeOffset? prev, DateTimeOffset? curr)
    {
        if (prev is null && curr is null) return false;
        if (prev is null || curr is null) return true;
        return (curr.Value - prev.Value).Duration() > TimeSpan.FromSeconds(30);
    }

    public static DateTimeOffset ComputeNextIntervalRunUtc(
        DateTimeOffset fromUtc,
        int intervalMinutes,
        int jitterMinutes,
        Random? rng = null)
    {
        int baseMin = Math.Clamp(intervalMinutes <= 0 ? 270 : intervalMinutes, 30, 10080);
        int jitterMax = Math.Clamp(jitterMinutes < 0 ? 0 : jitterMinutes, 0, 120);
        int extra = jitterMax == 0 ? 0 : (rng ?? Random.Shared).Next(0, jitterMax + 1);
        return fromUtc.AddMinutes(baseMin + extra);
    }

    public static bool ShouldRunIntervalNow(DateTimeOffset nowUtc, DateTimeOffset? nextIntervalRunUtc)
        => nextIntervalRunUtc is null || nowUtc >= nextIntervalRunUtc.Value;

    public static string? FindDueScheduleSlot(
        DateTimeOffset nowLocal,
        string? scheduledTimesRaw,
        string? lastFiredSlotKey,
        int graceMinutes = 15)
    {
        var times = WarmupPromptGenerator.ParseScheduledTimes(scheduledTimesRaw);
        if (times.Count == 0) return null;

        var today = DateOnly.FromDateTime(nowLocal.DateTime);
        foreach (var t in times)
        {
            var slotLocal = new DateTimeOffset(today.ToDateTime(t), nowLocal.Offset);
            var delta = nowLocal - slotLocal;
            if (delta >= TimeSpan.Zero && delta <= TimeSpan.FromMinutes(Math.Max(1, graceMinutes)))
            {
                string key = slotLocal.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                if (!string.Equals(key, lastFiredSlotKey, StringComparison.Ordinal))
                    return key;
            }
        }
        return null;
    }
}
