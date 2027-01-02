using System.Globalization;

namespace Core.Accounts.Warmup;

/// <summary>生成极轻量随机算术唤醒提示词，并解析用户配置的每日固定定时时间点。</summary>
public static class WarmupPromptGenerator
{
    public static string GenerateArithmeticPrompt(Random? rng = null)
    {
        rng ??= Random.Shared;
        int a = rng.Next(10, 99);
        int b = rng.Next(1, 50);
        bool add = rng.Next(0, 2) == 0;
        if (!add && b > a)
            (a, b) = (b, a);

        char op = add ? '+' : '-';
        return $"Reply with only the number, no words, no tools: {a} {op} {b} = ?";
    }

    public static List<TimeOnly> ParseScheduledTimes(string? raw)
    {
        var result = new List<TimeOnly>();
        if (string.IsNullOrWhiteSpace(raw))
            return result;

        var tokens = raw.Split(new[] { ',', ';', '，', '；', '\r', '\n', '\t', ' ' },
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var seen = new HashSet<TimeOnly>();
        foreach (var token in tokens)
        {
            if (TimeOnly.TryParseExact(token, new[] { "HH:mm", "H:mm" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)
                && seen.Add(t))
            {
                result.Add(t);
            }
        }

        result.Sort();
        return result;
    }
}
