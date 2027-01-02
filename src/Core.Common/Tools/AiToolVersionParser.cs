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
    /// 按 SemVer 2.0 比较两个版本号（自动忽略末尾多余的 .0，如 2.43.1.0 == 2.43.1；
    /// 预发布版本低于正式版，预发布分段如 rc.2 &lt; rc.10 按数值比较）。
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
            return lIsPre ? ComparePreRelease(lPre!, rPre!) : 0;
        return lIsPre ? -1 : 1;
    }

    public static bool IsUpdateAvailable(string? localVersion, string? latestVersion)
        => Compare(localVersion, latestVersion) is < 0;

    /// <summary>
    /// 解析 electron-updater 的 .yml 更新清单（如 stable.yml / latest.yml），
    /// 提取 version、path（回退 files[0].url）与 releaseDate。
    /// </summary>
    public static (string? Version, string? FilePath, string? ReleaseDate) ParseElectronUpdaterYaml(string? yaml)
    {
        if (string.IsNullOrWhiteSpace(yaml)) return (null, null, null);

        string? version = null;
        string? path = null;
        string? firstFileUrl = null;
        string? releaseDate = null;
        bool inFiles = false;

        foreach (var rawLine in yaml.Split('\n'))
        {
            string line = rawLine.TrimEnd('\r');
            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#')) continue;

            bool isTopLevel = line.Length > 0 && !char.IsWhiteSpace(line[0]);
            if (isTopLevel)
            {
                inFiles = false;
                if (trimmed.StartsWith("version:", StringComparison.OrdinalIgnoreCase))
                    version = UnquoteYamlValue(trimmed["version:".Length..]);
                else if (trimmed.StartsWith("path:", StringComparison.OrdinalIgnoreCase))
                    path = UnquoteYamlValue(trimmed["path:".Length..]);
                else if (trimmed.StartsWith("releaseDate:", StringComparison.OrdinalIgnoreCase))
                    releaseDate = UnquoteYamlValue(trimmed["releaseDate:".Length..]);
                else if (string.Equals(trimmed, "files:", StringComparison.OrdinalIgnoreCase))
                    inFiles = true;
            }
            else if (inFiles && firstFileUrl is null)
            {
                string item = trimmed.StartsWith("- ", StringComparison.Ordinal) ? trimmed[2..].Trim() : trimmed;
                if (item.StartsWith("url:", StringComparison.OrdinalIgnoreCase))
                    firstFileUrl = UnquoteYamlValue(item["url:".Length..]);
            }
        }

        string? cleanVer = ExtractVersion(version) ?? (string.IsNullOrWhiteSpace(version) ? null : version.Trim());
        string? resolvedPath = !string.IsNullOrWhiteSpace(path) ? path : firstFileUrl;
        return (cleanVer, string.IsNullOrWhiteSpace(resolvedPath) ? null : resolvedPath, string.IsNullOrWhiteSpace(releaseDate) ? null : releaseDate);
    }

    private static string UnquoteYamlValue(string raw)
    {
        string val = raw.Trim();
        if (val.Length >= 2 && ((val[0] == '\'' && val[^1] == '\'') || (val[0] == '"' && val[^1] == '"')))
            val = val[1..^1].Trim();
        return val;
    }

    private static int ComparePreRelease(string left, string right)
    {
        var lParts = left.Split('.', StringSplitOptions.RemoveEmptyEntries);
        var rParts = right.Split('.', StringSplitOptions.RemoveEmptyEntries);
        int minLen = Math.Min(lParts.Length, rParts.Length);
        for (int i = 0; i < minLen; i++)
        {
            string ls = lParts[i];
            string rs = rParts[i];
            bool lNum = int.TryParse(ls, out int li) && li >= 0;
            bool rNum = int.TryParse(rs, out int ri) && ri >= 0;
            if (lNum && rNum)
            {
                if (li != ri) return li.CompareTo(ri);
            }
            else if (lNum != rNum)
            {
                // SemVer 2.0：纯数字标识符优先级低于非数字标识符
                return lNum ? -1 : 1;
            }
            else
            {
                int cmp = string.Compare(ls, rs, StringComparison.OrdinalIgnoreCase);
                if (cmp != 0) return cmp;
            }
        }
        return lParts.Length.CompareTo(rParts.Length);
    }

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
