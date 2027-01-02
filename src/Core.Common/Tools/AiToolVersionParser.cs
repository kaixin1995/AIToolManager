using System.Text.RegularExpressions;

namespace Core.Common.Tools;

public static class AiToolVersionParser
{
    private static readonly Regex VersionRegex = new(
        @"(?<![A-Za-z0-9])v?(\d+\.\d+(?:\.\d+){0,3}(?:-[0-9A-Za-z.-]+)?)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex AntigravityWinX64UrlRegex = new(
        @"https://storage\.googleapis\.com/antigravity-public/antigravity-hub/[^""\s)]+/windows-x64/Antigravity-x64\.exe",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static string? ExtractVersion(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var m = VersionRegex.Match(raw.Trim());
        return m.Success ? m.Groups[1].Value : null;
    }

    public static string? ExtractAntigravityDesktopWinX64Url(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return null;
        var m = AntigravityWinX64UrlRegex.Match(markdown);
        return m.Success ? m.Value : null;
    }

    /// <summary>
    /// 比较两个版本号（自动忽略末尾多余的 .0，如 2.43.1.0 == 2.43.1；预发布版本低于正式版）。
    /// 若任一版本号无法解析则返回 null。
    /// </summary>
    public static int? Compare(string? left, string? right)
    {
        if (!TryParse(left, out var lNums, out var lPre) || !TryParse(right, out var rNums, out var rPre))
            return null;

        int maxLen = Math.Max(lNums.Length, rNums.Length);
        for (int i = 0; i < maxLen; i++)
        {
            int lv = i < lNums.Length ? lNums[i] : 0;
            int rv = i < rNums.Length ? rNums[i] : 0;
            if (lv != rv) return lv.CompareTo(rv);
        }

        // 数字部分相等时比较预发布后缀：无预发布（正式版） > 有预发布
        bool lIsPre = !string.IsNullOrEmpty(lPre);
        bool rIsPre = !string.IsNullOrEmpty(rPre);
        if (lIsPre == rIsPre)
            return lIsPre ? string.Compare(lPre, rPre, StringComparison.OrdinalIgnoreCase) : 0;
        return lIsPre ? -1 : 1;
    }

    public static bool IsUpdateAvailable(string? localVersion, string? latestVersion)
        => Compare(localVersion, latestVersion) is < 0;

    private static bool TryParse(string? raw, out int[] numbers, out string? preRelease)
    {
        numbers = Array.Empty<int>();
        preRelease = null;

        var extracted = ExtractVersion(raw);
        if (string.IsNullOrWhiteSpace(extracted)) return false;

        int dash = extracted.IndexOf('-');
        string core = dash >= 0 ? extracted[..dash] : extracted;
        preRelease = dash >= 0 ? extracted[(dash + 1)..] : null;

        var parts = core.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return false;

        var parsed = new int[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            if (!int.TryParse(parts[i], out parsed[i]) || parsed[i] < 0)
                return false;
        }
        numbers = parsed;
        return true;
    }
}
