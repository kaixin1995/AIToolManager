using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Core.Accounts.AiToolSync;

/// <summary>
/// 同步令牌本地加密保护器：Windows 下使用 DPAPI (DataProtectionScope.CurrentUser) + 独立用途熵加密，
/// 避免同步密钥以明文躺在 config.json 里；支持平滑兼容只读解密与清空。
/// </summary>
public static class SyncTokenProtector
{
    private const string Prefix = "dpapi:";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AIToolManager:AiToolSync:v1");
    private static readonly byte[] LegacyEntropy = Encoding.UTF8.GetBytes("AntigravityManager:AiToolSync:v1");

    public static bool HasStoredToken(string? stored) => !string.IsNullOrWhiteSpace(stored);

    public static string Protect(string? plainToken)
    {
        if (string.IsNullOrWhiteSpace(plainToken)) return "";
        string trimmed = plainToken.Trim();
        if (OperatingSystem.IsWindows())
            return ProtectWindows(trimmed);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(trimmed));
    }

    public static string? Unprotect(string? stored)
    {
        if (string.IsNullOrWhiteSpace(stored)) return null;
        string trimmed = stored.Trim();
        if (trimmed.StartsWith(Prefix, StringComparison.Ordinal))
        {
            if (!OperatingSystem.IsWindows()) return null;
            return UnprotectWindows(trimmed[Prefix.Length..]);
        }
        // 若用户手工粘贴了明文 atsync_，直接兼容读取
        if (trimmed.StartsWith("atsync_", StringComparison.Ordinal))
            return trimmed;
        try
        {
            return Encoding.UTF8.GetString(Convert.FromBase64String(trimmed));
        }
        catch
        {
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private static string ProtectWindows(string plain)
    {
        byte[] raw = Encoding.UTF8.GetBytes(plain);
        byte[] cipher = ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(cipher);
    }

    [SupportedOSPlatform("windows")]
    private static string? UnprotectWindows(string base64Cipher)
    {
        byte[] cipher;
        try { cipher = Convert.FromBase64String(base64Cipher); }
        catch { return null; }

        try
        {
            byte[] raw = ProtectedData.Unprotect(cipher, Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(raw);
        }
        catch
        {
            // 平滑兼容从旧版 AntigravityManager 迁移过来的 DPAPI 密文
            try
            {
                byte[] legacyRaw = ProtectedData.Unprotect(cipher, LegacyEntropy, DataProtectionScope.CurrentUser);
                return Encoding.UTF8.GetString(legacyRaw);
            }
            catch
            {
                return null;
            }
        }
    }

    /// <summary>生成脱敏预览（仅保留前缀 atsync_xxxx 与尾 4 位）。</summary>
    public static string Mask(string? plainToken)
    {
        if (string.IsNullOrWhiteSpace(plainToken)) return "";
        string s = plainToken.Trim();
        if (s.Length <= 16) return new string('*', s.Length);
        return s[..13] + "…" + s[^4..];
    }
}
