using Core.Common.Config;

namespace Core.Accounts.Switching;

public sealed record AutoSwitchCandidate(
    string Id,
    string DisplayName,
    string Email,
    string SubscriptionTier,
    bool IsAiToolManaged,
    bool IsProxyActiveInAiTool,
    bool IsLeasedByOtherDevice,
    bool IsHealthy,
    int Gemini5hPct,
    int GeminiWeeklyPct,
    int ClaudePct);

/// <summary>
/// Antigravity 低额度自动切号纯策略评估器：
/// 严格执行独占防封号守卫——永不自动切换到他机占用账号，默认跳过 AI-Tool 代理池启用账号，避免多端并发撞车。
/// </summary>
public static class AutoSwitchPolicyEvaluator
{
    private const int MinimumGainPct = 10;

    public static (bool ShouldSwitch, string Reason) EvaluateTrigger(
        int currentGemini5hPct,
        int currentGeminiWeeklyPct,
        AutoSwitchConfig config,
        DateTimeOffset? lastAutoSwitchUtc,
        DateTimeOffset nowUtc)
    {
        if (!config.Enabled)
            return (false, "未启用自动切号");

        if (lastAutoSwitchUtc is { } last
            && (nowUtc - last) < TimeSpan.FromMinutes(Math.Max(1, config.CooldownMinutes)))
        {
            return (false, "处于自动切号冷却期");
        }

        if (currentGemini5hPct < 0 && currentGeminiWeeklyPct < 0)
            return (false, "当前账号暂无配额数据");

        if (currentGemini5hPct >= 0 && currentGemini5hPct <= config.Gemini5hThresholdPct)
            return (true, $"Gemini 5H 剩余 {currentGemini5hPct}% ≤ {config.Gemini5hThresholdPct}%");

        if (config.GeminiWeeklyThresholdPct > 0
            && currentGeminiWeeklyPct >= 0
            && currentGeminiWeeklyPct <= config.GeminiWeeklyThresholdPct)
        {
            return (true, $"Gemini 周剩余 {currentGeminiWeeklyPct}% ≤ {config.GeminiWeeklyThresholdPct}%");
        }

        return (false, "当前账号额度高于阈值");
    }

    public static List<AutoSwitchCandidate> RankSafeCandidates(
        string? currentAccountId,
        IEnumerable<AutoSwitchCandidate> candidates,
        int currentGemini5hPct,
        int currentGeminiWeeklyPct,
        AutoSwitchConfig config)
    {
        int minTarget = Math.Clamp(config.MinTargetRemainingPct, 5, 100);

        return candidates
            .Where(c =>
            {
                if (!string.IsNullOrWhiteSpace(currentAccountId)
                    && string.Equals(c.Id, currentAccountId, StringComparison.OrdinalIgnoreCase))
                    return false;
                if (!c.IsHealthy) return false;
                // 硬性防封号红线：绝不自动切向其他设备正在占用的账号
                if (c.IsLeasedByOtherDevice) return false;
                // 默认严格跳过正在 AI-Tool 代理池启用中的账号
                if (c.IsAiToolManaged && c.IsProxyActiveInAiTool && !config.AllowTakeoverProxyPoolAccount)
                    return false;

                int eff5h = c.Gemini5hPct >= 0 ? c.Gemini5hPct : c.GeminiWeeklyPct;
                if (eff5h < minTarget) return false;
                if (c.GeminiWeeklyPct >= 0 && c.GeminiWeeklyPct < minTarget) return false;

                bool beats5h = eff5h >= Math.Max(0, currentGemini5hPct) + MinimumGainPct;
                bool beatsWeekly = currentGeminiWeeklyPct >= 0 && c.GeminiWeeklyPct >= currentGeminiWeeklyPct + MinimumGainPct;
                return beats5h || beatsWeekly;
            })
            .OrderByDescending(c =>
            {
                int eff5h = c.Gemini5hPct >= 0 ? c.Gemini5hPct : c.GeminiWeeklyPct;
                int effWeekly = c.GeminiWeeklyPct >= 0 ? c.GeminiWeeklyPct : c.Gemini5hPct;
                return (eff5h * 0.65) + (effWeekly * 0.35);
            })
            .ThenBy(c => c.IsProxyActiveInAiTool ? 1 : 0)
            .ThenByDescending(c => TierWeight(c.SubscriptionTier))
            .ThenByDescending(c => c.ClaudePct)
            .ToList();
    }

    private static int TierWeight(string? tier) => (tier ?? "").Trim().ToUpperInvariant() switch
    {
        "ULTRA" => 3,
        "PRO" or "ENTERPRISE" => 2,
        _ => 1,
    };
}
