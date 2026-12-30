using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Core.Accounts.Models;
using Core.Common.Logging;

namespace Core.Accounts.Switching;

/// <summary>
/// Windows 凭据管理器（对齐 Antigravity 2.x 与 2.43+ slottedTokenStorage 双槽位）：
/// - 标准个人槽位：target = "gemini:antigravity"，user = "antigravity"（对应 1071006060591-... OAuth 客户端）；
/// - 2.43+ 统一槽位：target = "gemini:antigravity-unified"，user = "antigravity-unified"，payload 含 unified=true（对应 884354919052-... 统一/企业客户端）。
/// 切号到个人槽位时必须同步清理残留的统一槽位，避免 Antigravity 2.43+ 继续读取旧的 unified 凭据导致切号不生效。
/// </summary>
public static class KeyringStore
{
    public const string TargetName = "gemini:antigravity";
    public const string UserName = "antigravity";
    public const string UnifiedTargetName = "gemini:antigravity-unified";
    public const string UnifiedUserName = "antigravity-unified";
    private const uint CredTypeGeneric = 1;
    private const uint CredPersistLocalMachine = 2;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIALW
    {
        public uint Flags;
        public uint Type;
        public IntPtr TargetName;
        public IntPtr Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public IntPtr TargetAlias;
        public IntPtr UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CredWriteW")]
    private static extern bool CredWriteW(ref CREDENTIALW credential, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CredReadW")]
    private static extern bool CredReadW(string targetName, uint type, uint flags,
        out IntPtr credentialPtr);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CredDeleteW")]
    private static extern bool CredDeleteW(string targetName, uint type, uint flags);

    [DllImport("advapi32.dll", EntryPoint = "CredFree")]
    private static extern void CredFree(IntPtr cred);

    private class KeyringTokenDetails
    {
        [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
        [JsonPropertyName("token_type")] public string TokenType { get; set; } = "Bearer";
        [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; } = "";
        [JsonPropertyName("expiry")] public string Expiry { get; set; } = "";
        [JsonPropertyName("expires_in")] public long? ExpiresIn { get; set; }
    }

    private class KeyringPayload
    {
        [JsonPropertyName("token")] public KeyringTokenDetails Token { get; set; } = new();
        [JsonPropertyName("auth_method")] public string AuthMethod { get; set; } = "consumer";
        [JsonPropertyName("unified")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? Unified { get; set; }
        [JsonPropertyName("id_token_email")] public string? IdTokenEmail { get; set; }
        [JsonPropertyName("id_token")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? IdToken { get; set; }
    }

    /// <summary>判断该令牌是否归属 Antigravity 2.43+ 统一/企业 OAuth 客户端（884354919052-...）。</summary>
    public static bool IsUnifiedClient(TokenData token)
        => !string.IsNullOrWhiteSpace(token.OauthClientKey)
           && (token.OauthClientKey.Contains("gcp", StringComparison.OrdinalIgnoreCase)
               || token.OauthClientKey.Contains("unified", StringComparison.OrdinalIgnoreCase)
               || token.OauthClientKey.Contains("vertex", StringComparison.OrdinalIgnoreCase));

    /// <summary>构建与 Antigravity 凭据管理器一致的 payload JSON（支持标准槽位与 2.43+ unified 槽位）。</summary>
    public static string BuildPayload(TokenData token, bool unified = false)
    {
        // 过期时间戳统一为秒并格式化为 RFC3339 带微秒
        long expirySecs = token.ExpiryTimestamp > 10_000_000_000
            ? token.ExpiryTimestamp / 1000
            : token.ExpiryTimestamp;
        if (expirySecs <= 0) expirySecs = Account.NowSec() + 3599;
        var expiry = DateTimeOffset.FromUnixTimeSeconds(expirySecs).ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'");

        var payload = new KeyringPayload
        {
            Token = new KeyringTokenDetails
            {
                AccessToken = token.AccessToken,
                TokenType = "Bearer",
                RefreshToken = token.RefreshToken,
                Expiry = expiry,
                ExpiresIn = 3599,
            },
            AuthMethod = "consumer",
            Unified = unified ? true : null,
            IdTokenEmail = token.Email,
            IdToken = token.IdToken,
        };
        return JsonSerializer.Serialize(payload);
    }

    /// <summary>写入凭据（个人槽位时自动清理残留 unified 槽位，统一槽位时双写保障兼容）。</summary>
    public static bool Write(TokenData token)
    {
        bool unified = IsUnifiedClient(token);
        bool legacyOk = WriteTarget(TargetName, UserName, BuildPayload(token, unified: false));
        if (unified)
        {
            bool unifiedOk = WriteTarget(UnifiedTargetName, UnifiedUserName, BuildPayload(token, unified: true));
            return unifiedOk || legacyOk;
        }

        // 切回个人客户端（1071006060591-...）时删除残留的 gemini:antigravity-unified，
        // 防止 Antigravity 2.43+ 的 slottedTokenStorage 继续命中旧的统一登录会话
        DeleteUnified();
        return legacyOk;
    }

    private static bool WriteTarget(string targetName, string userName, string secret)
    {
        IntPtr targetPtr = IntPtr.Zero, userPtr = IntPtr.Zero, blobPtr = IntPtr.Zero;
        try
        {
            targetPtr = Marshal.StringToHGlobalUni(targetName);
            userPtr = Marshal.StringToHGlobalUni(userName);
            byte[] blob = Encoding.UTF8.GetBytes(secret);
            blobPtr = Marshal.AllocHGlobal(blob.Length);
            Marshal.Copy(blob, 0, blobPtr, blob.Length);

            var cred = new CREDENTIALW
            {
                Flags = 0,
                Type = CredTypeGeneric,
                TargetName = targetPtr,
                Comment = IntPtr.Zero,
                CredentialBlobSize = (uint)blob.Length,
                CredentialBlob = blobPtr,
                Persist = CredPersistLocalMachine,
                AttributeCount = 0,
                Attributes = IntPtr.Zero,
                TargetAlias = IntPtr.Zero,
                UserName = userPtr,
            };
            return CredWriteW(ref cred, 0);
        }
        finally
        {
            if (targetPtr != IntPtr.Zero) Marshal.FreeHGlobal(targetPtr);
            if (userPtr != IntPtr.Zero) Marshal.FreeHGlobal(userPtr);
            if (blobPtr != IntPtr.Zero) Marshal.FreeHGlobal(blobPtr);
        }
    }

    /// <summary>读取凭据 payload JSON（兼容 Antigravity 2.43+ 统一槽位与经典槽位）。</summary>
    public static string? Read()
    {
        bool preferUnified = File.Exists(FileCredentialStore.UnifiedSessionFlagPath);
        if (preferUnified)
            return ReadTarget(UnifiedTargetName) ?? ReadTarget(TargetName);
        return ReadTarget(TargetName) ?? ReadTarget(UnifiedTargetName);
    }

    private static string? ReadTarget(string targetName)
    {
        if (!CredReadW(targetName, CredTypeGeneric, 0, out var credPtr))
            return null;
        try
        {
            var cred = Marshal.PtrToStructure<CREDENTIALW>(credPtr);
            if (cred.CredentialBlobSize == 0 || cred.CredentialBlob == IntPtr.Zero) return null;
            var bytes = new byte[cred.CredentialBlobSize];
            Marshal.Copy(cred.CredentialBlob, bytes, 0, bytes.Length);
            return Encoding.UTF8.GetString(bytes);
        }
        finally
        {
            CredFree(credPtr);
        }
    }

    /// <summary>删除经典槽位凭据。</summary>
    public static void Delete()
    {
        try { CredDeleteW(TargetName, CredTypeGeneric, 0); } catch { /* ignore */ }
    }

    /// <summary>删除 Antigravity 2.43+ 统一槽位凭据。</summary>
    public static void DeleteUnified()
    {
        try { CredDeleteW(UnifiedTargetName, CredTypeGeneric, 0); } catch { /* ignore */ }
    }

    /// <summary>从凭据中提取 refresh_token（探测匹配用）。</summary>
    public static string? ReadRefreshToken()
    {
        var json = Read();
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("token", out var token)
                && token.ValueKind == JsonValueKind.Object
                && token.TryGetProperty("refresh_token", out var rt))
                return rt.GetString();
        }
        catch { /* ignore */ }
        return null;
    }
}
