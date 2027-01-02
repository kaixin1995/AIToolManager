using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Core.Accounts.Models;

namespace Core.Accounts.AiToolSync;

public sealed class SyncQuotaWindowDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("usedPercent")] public double? UsedPercent { get; set; }
    [JsonPropertyName("resetLabel")] public string ResetLabel { get; set; } = "";
    [JsonPropertyName("resetAtUtc")] public string? ResetAtUtc { get; set; }
    [JsonPropertyName("limitWindowSeconds")] public double? LimitWindowSeconds { get; set; }
}

public sealed class SyncActiveLeaseDto
{
    [JsonPropertyName("clientId")] public string? ClientId { get; set; }
    [JsonPropertyName("clientName")] public string? ClientName { get; set; }
    [JsonPropertyName("deviceId")] public string? DeviceId { get; set; }
    [JsonPropertyName("deviceName")] public string? DeviceName { get; set; }
    [JsonPropertyName("remoteIp")] public string? RemoteIp { get; set; }
    [JsonPropertyName("leasedAt")] public string? LeasedAt { get; set; }
    [JsonPropertyName("lastSeenAt")] public string? LastSeenAt { get; set; }
}

public sealed class SyncCodexAccountDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("email")] public string? Email { get; set; }
    [JsonPropertyName("accountId")] public string? AccountId { get; set; }
    [JsonPropertyName("planType")] public string? PlanType { get; set; }
    [JsonPropertyName("linkedSiteId")] public string LinkedSiteId { get; set; } = "";
    [JsonPropertyName("isEnabled")] public bool IsEnabled { get; set; }
    [JsonPropertyName("requiresReauth")] public bool RequiresReauth { get; set; }
    [JsonPropertyName("isQuotaCooling")] public bool IsQuotaCooling { get; set; }
    [JsonPropertyName("quotaCoolingUntil")] public string? QuotaCoolingUntil { get; set; }
    [JsonPropertyName("fiveHourUsedPercent")] public double? FiveHourUsedPercent { get; set; }
    [JsonPropertyName("weeklyUsedPercent")] public double? WeeklyUsedPercent { get; set; }
    [JsonPropertyName("windows")] public List<SyncQuotaWindowDto> Windows { get; set; } = new();
    [JsonPropertyName("lastQuotaCheckedAt")] public string? LastQuotaCheckedAt { get; set; }
    [JsonPropertyName("tokenExpiresAt")] public string? TokenExpiresAt { get; set; }
    [JsonPropertyName("createdAt")] public string CreatedAt { get; set; } = "";
    [JsonPropertyName("activeLease")] public SyncActiveLeaseDto? ActiveLease { get; set; }
}

public sealed class SyncCodexLeaseDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("email")] public string? Email { get; set; }
    [JsonPropertyName("accountId")] public string? AccountId { get; set; }
    [JsonPropertyName("planType")] public string? PlanType { get; set; }
    [JsonPropertyName("linkedSiteId")] public string LinkedSiteId { get; set; } = "";
    [JsonPropertyName("accessToken")] public string AccessToken { get; set; } = "";
    [JsonPropertyName("refreshToken")] public string RefreshToken { get; set; } = "";
    [JsonPropertyName("idToken")] public string IdToken { get; set; } = "";
    [JsonPropertyName("tokenExpiresAt")] public string? TokenExpiresAt { get; set; }
    [JsonPropertyName("lastRefreshAt")] public string? LastRefreshAt { get; set; }
    [JsonPropertyName("refreshed")] public bool Refreshed { get; set; }
    [JsonPropertyName("activeLease")] public SyncActiveLeaseDto? ActiveLease { get; set; }
    [JsonPropertyName("takenOverFrom")] public SyncActiveLeaseDto? TakenOverFrom { get; set; }
}

public sealed class SyncPingResult
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("clientId")] public string ClientId { get; set; } = "";
    [JsonPropertyName("clientName")] public string ClientName { get; set; } = "";
    [JsonPropertyName("scopes")] public List<string> Scopes { get; set; } = new();
    [JsonPropertyName("serverTime")] public string ServerTime { get; set; } = "";
}

public sealed class SyncUsageEntryDto
{
    [JsonPropertyName("eventKey")] public string EventKey { get; set; } = "";
    [JsonPropertyName("accountId")] public string AccountId { get; set; } = "";
    [JsonPropertyName("linkedSiteId")] public string LinkedSiteId { get; set; } = "";
    [JsonPropertyName("sessionId")] public string SessionId { get; set; } = "";
    [JsonPropertyName("turnId")] public string TurnId { get; set; } = "";
    [JsonPropertyName("model")] public string Model { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "success";
    [JsonPropertyName("errorMessage")] public string ErrorMessage { get; set; } = "";
    [JsonPropertyName("httpStatusCode")] public int? HttpStatusCode { get; set; }
    [JsonPropertyName("inputTokens")] public int InputTokens { get; set; }
    [JsonPropertyName("cachedTokens")] public int CachedTokens { get; set; }
    [JsonPropertyName("outputTokens")] public int OutputTokens { get; set; }
    [JsonPropertyName("totalTokens")] public int TotalTokens { get; set; }
    [JsonPropertyName("isStreaming")] public bool IsStreaming { get; set; } = true;
    [JsonPropertyName("firstTokenLatencyMs")] public int FirstTokenLatencyMs { get; set; }
    [JsonPropertyName("totalDurationMs")] public int TotalDurationMs { get; set; }
    [JsonPropertyName("reasoningEffort")] public string ReasoningEffort { get; set; } = "";
    [JsonPropertyName("requestedAt")] public string RequestedAt { get; set; } = "";
}

public sealed class SyncUsageIngestResult
{
    [JsonPropertyName("inserted")] public int Inserted { get; set; }
    [JsonPropertyName("duplicates")] public int Duplicates { get; set; }
    [JsonPropertyName("skipped")] public int Skipped { get; set; }
}

public sealed class SyncReportCredentialResult
{
    [JsonPropertyName("updated")] public bool Updated { get; set; }
    [JsonPropertyName("siteSynced")] public bool SiteSynced { get; set; }
}

public sealed class SyncCodexQuotaRefreshDto
{
    [JsonPropertyName("accountId")] public string AccountId { get; set; } = "";
    [JsonPropertyName("planType")] public string? PlanType { get; set; }
    [JsonPropertyName("fiveHourUsedPercent")] public double? FiveHourUsedPercent { get; set; }
    [JsonPropertyName("weeklyUsedPercent")] public double? WeeklyUsedPercent { get; set; }
    [JsonPropertyName("windows")] public List<SyncQuotaWindowDto> Windows { get; set; } = new();
    [JsonPropertyName("checkedAt")] public string? CheckedAt { get; set; }
}

public sealed class SyncDeviceProfileDto
{
    [JsonPropertyName("machineId")] public string MachineId { get; set; } = "";
    [JsonPropertyName("macMachineId")] public string MacMachineId { get; set; } = "";
    [JsonPropertyName("devDeviceId")] public string DevDeviceId { get; set; } = "";
    [JsonPropertyName("sqmId")] public string SqmId { get; set; } = "";

    public bool IsValid =>
        !string.IsNullOrWhiteSpace(MachineId)
        && !string.IsNullOrWhiteSpace(MacMachineId)
        && !string.IsNullOrWhiteSpace(DevDeviceId)
        && !string.IsNullOrWhiteSpace(SqmId);

    public DeviceProfile ToDeviceProfile() => new(MachineId.Trim(), MacMachineId.Trim(), DevDeviceId.Trim(), SqmId.Trim());

    public static SyncDeviceProfileDto FromDeviceProfile(DeviceProfile p) => new()
    {
        MachineId = p.MachineId,
        MacMachineId = p.MacMachineId,
        DevDeviceId = p.DevDeviceId,
        SqmId = p.SqmId,
    };
}

public sealed class SyncGoogleAccountDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("email")] public string? Email { get; set; }
    [JsonPropertyName("accountKind")] public string AccountKind { get; set; } = "Antigravity";
    [JsonPropertyName("projectId")] public string? ProjectId { get; set; }
    [JsonPropertyName("subscriptionTier")] public string? SubscriptionTier { get; set; }
    [JsonPropertyName("creditAmount")] public int? CreditAmount { get; set; }
    [JsonPropertyName("linkedSiteId")] public string LinkedSiteId { get; set; } = "";
    [JsonPropertyName("isEnabled")] public bool IsEnabled { get; set; }
    [JsonPropertyName("manuallyDisabled")] public bool ManuallyDisabled { get; set; }
    [JsonPropertyName("requiresReauth")] public bool RequiresReauth { get; set; }
    [JsonPropertyName("disabledByUpstream")] public bool DisabledByUpstream { get; set; }
    [JsonPropertyName("isQuotaCooling")] public bool IsQuotaCooling { get; set; }
    [JsonPropertyName("quotaCoolingUntil")] public string? QuotaCoolingUntil { get; set; }
    [JsonPropertyName("hasDeviceProfile")] public bool HasDeviceProfile { get; set; }
    [JsonPropertyName("deviceProfileFingerprint")] public string DeviceProfileFingerprint { get; set; } = "";
    [JsonPropertyName("windows")] public List<SyncQuotaWindowDto> Windows { get; set; } = new();
    [JsonPropertyName("lastQuotaCheckedAt")] public string? LastQuotaCheckedAt { get; set; }
    [JsonPropertyName("tokenExpiresAt")] public string? TokenExpiresAt { get; set; }
    [JsonPropertyName("createdAt")] public string CreatedAt { get; set; } = "";
    [JsonPropertyName("activeLease")] public SyncActiveLeaseDto? ActiveLease { get; set; }
}

public sealed class SyncGoogleLeaseDto
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("displayName")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("email")] public string? Email { get; set; }
    [JsonPropertyName("accountKind")] public string AccountKind { get; set; } = "Antigravity";
    [JsonPropertyName("projectId")] public string? ProjectId { get; set; }
    [JsonPropertyName("subscriptionTier")] public string? SubscriptionTier { get; set; }
    [JsonPropertyName("linkedSiteId")] public string LinkedSiteId { get; set; } = "";
    [JsonPropertyName("accessToken")] public string AccessToken { get; set; } = "";
    [JsonPropertyName("refreshToken")] public string RefreshToken { get; set; } = "";
    [JsonPropertyName("scope")] public string? Scope { get; set; }
    [JsonPropertyName("tokenExpiresAt")] public string? TokenExpiresAt { get; set; }
    [JsonPropertyName("lastRefreshAt")] public string? LastRefreshAt { get; set; }
    [JsonPropertyName("refreshed")] public bool Refreshed { get; set; }
    [JsonPropertyName("deviceProfile")] public SyncDeviceProfileDto? DeviceProfile { get; set; }
    [JsonPropertyName("proxyEnabled")] public bool ProxyEnabled { get; set; }
    [JsonPropertyName("proxyDisabledByLease")] public bool ProxyDisabledByLease { get; set; }
    [JsonPropertyName("activeLease")] public SyncActiveLeaseDto? ActiveLease { get; set; }
    [JsonPropertyName("takenOverFrom")] public SyncActiveLeaseDto? TakenOverFrom { get; set; }
}

public sealed class SyncGoogleQuotaRefreshDto
{
    [JsonPropertyName("accountId")] public string AccountId { get; set; } = "";
    [JsonPropertyName("planType")] public string? PlanType { get; set; }
    [JsonPropertyName("windows")] public List<SyncQuotaWindowDto> Windows { get; set; } = new();
    [JsonPropertyName("checkedAt")] public string? CheckedAt { get; set; }
}

public sealed class SyncBindDeviceProfileResult
{
    [JsonPropertyName("updated")] public bool Updated { get; set; }
    [JsonPropertyName("deviceProfile")] public SyncDeviceProfileDto? DeviceProfile { get; set; }
    [JsonPropertyName("deviceProfileFingerprint")] public string DeviceProfileFingerprint { get; set; } = "";
}

public sealed class AiToolSyncException : Exception
{
    public int StatusCode { get; }
    public string? ErrorCode { get; }
    public SyncActiveLeaseDto? ConflictHolder { get; }

    public AiToolSyncException(string message, int statusCode = 0, string? errorCode = null, SyncActiveLeaseDto? conflictHolder = null)
        : base(message)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        ConflictHolder = conflictHolder;
    }
}

/// <summary>
/// AI-Tool `/sync/v1/*` 安全同步客户端：
/// 严格执行 Bearer + HMAC-SHA256 全请求签名 + 时间戳 + 随机 Nonce；公网地址强制校验 HTTPS（仅 loopback / 私网地址允许 HTTP）。
/// </summary>
public sealed class AiToolSyncClient
{
    private const string HmacDeriveDomain = "aitool:client-sync:hmac-key:v1";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private static readonly HttpClient SharedDirectClient = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(3),
        ConnectTimeout = TimeSpan.FromSeconds(10),
    })
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    private readonly Func<HttpClient> _httpClientFactory;
    private readonly Func<DateTimeOffset> _now;

    public AiToolSyncClient(Func<HttpClient>? httpClientFactory = null, Func<DateTimeOffset>? now = null)
    {
        _httpClientFactory = httpClientFactory ?? (() => SharedDirectClient);
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    /// <summary>校验并归一化基地址：公网域名/公网 IP 强制 HTTPS，仅 localhost/内网段允许 HTTP。</summary>
    public static Uri ValidateBaseUrl(string? rawBaseUrl)
    {
        if (string.IsNullOrWhiteSpace(rawBaseUrl))
            throw new AiToolSyncException("请先配置 AI-Tool 服务地址");
        var trimmed = rawBaseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new AiToolSyncException($"AI-Tool 服务地址格式无效：{rawBaseUrl}");
        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
        {
            throw new AiToolSyncException("AI-Tool 服务地址仅支持 https:// 或 http://");
        }
        if (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) && !IsPrivateOrLoopbackHost(uri.Host))
        {
            throw new AiToolSyncException("公网 AI-Tool 地址必须使用 HTTPS 加密传输以保护凭据安全");
        }
        return uri;
    }

    public static bool IsPrivateOrLoopbackHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase)) return true;
        if (!System.Net.IPAddress.TryParse(host, out var ip)) return false;
        if (System.Net.IPAddress.IsLoopback(ip)) return true;
        byte[] b = ip.GetAddressBytes();
        if (b.Length == 4)
        {
            return b[0] == 10
                || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                || (b[0] == 192 && b[1] == 168);
        }
        return false;
    }

    /// <summary>由完整同步令牌派生 32 字节 HMAC-SHA256 密钥（与服务端 DeriveSigningKeyBase64 字节级一致）。</summary>
    public static byte[] DeriveSigningKey(string plainToken)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(HmacDeriveDomain));
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(plainToken.Trim()));
    }

    /// <summary>计算规范化请求签名（与服务端 ComputeRequestSignature 字节级一致）。</summary>
    public static string ComputeSignatureHex(string plainToken, string method, string pathWithQuery, string timestamp, string nonce, byte[] body)
    {
        byte[] signingKey = DeriveSigningKey(plainToken);
        byte[] bodyHash = SHA256.HashData(body);
        string bodyHashHex = Convert.ToHexString(bodyHash).ToLowerInvariant();
        string canonical = $"v1\n{method.Trim().ToUpperInvariant()}\n{pathWithQuery}\n{timestamp.Trim()}\n{nonce.Trim()}\n{bodyHashHex}";
        using var hmac = new HMACSHA256(signingKey);
        byte[] sig = hmac.ComputeHash(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(sig).ToLowerInvariant();
    }

    public Task<SyncPingResult> PingAsync(string baseUrl, string plainToken, string? clientId = null, CancellationToken ct = default)
        => SendAsync<SyncPingResult>(baseUrl, plainToken, clientId, HttpMethod.Get, "/sync/v1/ping", null, ct);

    public async Task<List<SyncCodexAccountDto>> ListCodexAccountsAsync(string baseUrl, string plainToken, string? clientId = null, CancellationToken ct = default)
    {
        var resp = await SendAsync<CodexAccountsEnvelope>(baseUrl, plainToken, clientId, HttpMethod.Get, "/sync/v1/codex/accounts", null, ct).ConfigureAwait(false);
        return resp.Accounts ?? new List<SyncCodexAccountDto>();
    }

    public static bool IsLeaseHeldByOtherDevice(SyncActiveLeaseDto? lease, string? localDeviceId, string? localClientId)
    {
        if (lease is null) return false;
        bool hasAnyIdentity = !string.IsNullOrWhiteSpace(lease.DeviceId)
                              || !string.IsNullOrWhiteSpace(lease.ClientId)
                              || !string.IsNullOrWhiteSpace(lease.DeviceName)
                              || !string.IsNullOrWhiteSpace(lease.ClientName);
        if (!hasAnyIdentity) return false;

        if (!string.IsNullOrWhiteSpace(lease.DeviceId) && !string.IsNullOrWhiteSpace(localDeviceId))
            return !string.Equals(lease.DeviceId.Trim(), localDeviceId.Trim(), StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(lease.ClientId) && !string.IsNullOrWhiteSpace(localClientId))
            return !string.Equals(lease.ClientId.Trim(), localClientId.Trim(), StringComparison.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(lease.DeviceName))
            return !string.Equals(lease.DeviceName.Trim(), Environment.MachineName, StringComparison.OrdinalIgnoreCase);

        return true;
    }

    public static bool IsLeaseHeldByCurrentDevice(SyncActiveLeaseDto? lease, string? localDeviceId, string? localClientId)
    {
        if (lease is null) return false;
        bool hasAnyIdentity = !string.IsNullOrWhiteSpace(lease.DeviceId)
                              || !string.IsNullOrWhiteSpace(lease.ClientId)
                              || !string.IsNullOrWhiteSpace(lease.DeviceName)
                              || !string.IsNullOrWhiteSpace(lease.ClientName);
        return hasAnyIdentity && !IsLeaseHeldByOtherDevice(lease, localDeviceId, localClientId);
    }

    public static string FormatLeaseHolderShort(SyncActiveLeaseDto? lease)
    {
        string raw = !string.IsNullOrWhiteSpace(lease?.DeviceName) ? lease!.DeviceName!.Trim()
            : !string.IsNullOrWhiteSpace(lease?.ClientName) ? lease!.ClientName!.Trim()
            : !string.IsNullOrWhiteSpace(lease?.RemoteIp) ? lease!.RemoteIp!.Trim()
            : "其他设备";
        return raw.Length > 12 ? raw[..12] + "…" : raw;
    }

    public static string FormatLeaseHolderDetails(SyncActiveLeaseDto? lease)
    {
        if (lease is null) return "其他设备（无详细租约信息）";
        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(lease.DeviceName)) lines.Add($"设备名：{lease.DeviceName}");
        if (!string.IsNullOrWhiteSpace(lease.ClientName)) lines.Add($"同步客户端：{lease.ClientName}");
        if (!string.IsNullOrWhiteSpace(lease.RemoteIp)) lines.Add($"来源 IP：{lease.RemoteIp}");
        if (!string.IsNullOrWhiteSpace(lease.LeasedAt))
        {
            string formattedTime = DateTimeOffset.TryParse(lease.LeasedAt, out var dt)
                ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
                : lease.LeasedAt;
            lines.Add($"切号时间：{formattedTime}");
        }
        return lines.Count > 0 ? string.Join("\n", lines) : "其他设备";
    }

    public Task<SyncCodexLeaseDto> LeaseCodexCredentialAsync(
        string baseUrl, string plainToken, string? clientId, string accountId,
        bool forceRefresh = false, string? deviceId = null, string? deviceName = null,
        bool forceTakeover = false, CancellationToken ct = default)
        => SendAsync<SyncCodexLeaseDto>(
            baseUrl, plainToken, clientId, HttpMethod.Post,
            $"/sync/v1/codex/accounts/{Uri.EscapeDataString(accountId)}/lease",
            new { forceRefresh, deviceId, deviceName, forceTakeover }, ct);

    public Task<SyncCodexQuotaRefreshDto> RefreshCodexQuotaAsync(string baseUrl, string plainToken, string? clientId, string accountId, CancellationToken ct = default)
        => SendAsync<SyncCodexQuotaRefreshDto>(
            baseUrl, plainToken, clientId, HttpMethod.Post,
            $"/sync/v1/codex/accounts/{Uri.EscapeDataString(accountId)}/refresh-quota",
            new { }, ct);

    public Task<SyncReportCredentialResult> ReportCodexCredentialAsync(
        string baseUrl, string plainToken, string? clientId, string accountId,
        string? previousRefreshToken, string accessToken, string refreshToken, string idToken, string? lastRefresh,
        CancellationToken ct = default)
        => SendAsync<SyncReportCredentialResult>(
            baseUrl, plainToken, clientId, HttpMethod.Post,
            $"/sync/v1/codex/accounts/{Uri.EscapeDataString(accountId)}/report-credential",
            new
            {
                previousRefreshToken = previousRefreshToken ?? "",
                accessToken,
                refreshToken,
                idToken,
                lastRefresh,
            }, ct);

    public Task<SyncUsageIngestResult> UploadCodexUsageLogsAsync(
        string baseUrl, string plainToken, string? clientId,
        IReadOnlyList<SyncUsageEntryDto> entries,
        CancellationToken ct = default)
        => SendAsync<SyncUsageIngestResult>(
            baseUrl, plainToken, clientId, HttpMethod.Post,
            "/sync/v1/codex/usage-logs",
            new { entries }, ct);

    // ---- Google (Antigravity) 同步端点 ----

    public async Task<List<SyncGoogleAccountDto>> ListGoogleAccountsAsync(string baseUrl, string plainToken, string? clientId = null, CancellationToken ct = default)
    {
        var resp = await SendAsync<GoogleAccountsEnvelope>(baseUrl, plainToken, clientId, HttpMethod.Get, "/sync/v1/google/accounts", null, ct).ConfigureAwait(false);
        return resp.Accounts ?? new List<SyncGoogleAccountDto>();
    }

    public Task<SyncGoogleLeaseDto> LeaseGoogleCredentialAsync(
        string baseUrl, string plainToken, string? clientId, string accountId,
        bool forceRefresh = false, bool exclusiveDesktop = true,
        string? deviceId = null, string? deviceName = null, bool forceTakeover = false,
        string? leasePurpose = null, CancellationToken ct = default)
        => SendAsync<SyncGoogleLeaseDto>(
            baseUrl, plainToken, clientId, HttpMethod.Post,
            $"/sync/v1/google/accounts/{Uri.EscapeDataString(accountId)}/lease",
            new { forceRefresh, exclusiveDesktop, deviceId, deviceName, forceTakeover, leasePurpose }, ct);

    public Task<SyncGoogleQuotaRefreshDto> RefreshGoogleQuotaAsync(string baseUrl, string plainToken, string? clientId, string accountId, CancellationToken ct = default)
        => SendAsync<SyncGoogleQuotaRefreshDto>(
            baseUrl, plainToken, clientId, HttpMethod.Post,
            $"/sync/v1/google/accounts/{Uri.EscapeDataString(accountId)}/refresh-quota",
            new { }, ct);

    public Task<SyncBindDeviceProfileResult> BindGoogleDeviceProfileAsync(
        string baseUrl, string plainToken, string? clientId, string accountId,
        DeviceProfile profile, bool force = false, CancellationToken ct = default)
        => SendAsync<SyncBindDeviceProfileResult>(
            baseUrl, plainToken, clientId, HttpMethod.Post,
            $"/sync/v1/google/accounts/{Uri.EscapeDataString(accountId)}/bind-device-profile",
            new { deviceProfile = SyncDeviceProfileDto.FromDeviceProfile(profile), force }, ct);

    public Task<SyncUsageIngestResult> UploadGoogleUsageLogsAsync(
        string baseUrl, string plainToken, string? clientId,
        IReadOnlyList<SyncUsageEntryDto> entries,
        CancellationToken ct = default)
        => SendAsync<SyncUsageIngestResult>(
            baseUrl, plainToken, clientId, HttpMethod.Post,
            "/sync/v1/google/usage-logs",
            new { entries }, ct);

    private async Task<T> SendAsync<T>(
        string baseUrl,
        string plainToken,
        string? clientId,
        HttpMethod method,
        string relativePathAndQuery,
        object? payload,
        CancellationToken ct)
    {
        string token = (plainToken ?? "").Trim();
        int dotIdx = token.IndexOf('.');
        if (string.IsNullOrWhiteSpace(token)
            || !token.StartsWith("atsync_", StringComparison.Ordinal)
            || dotIdx <= "atsync_".Length
            || dotIdx >= token.Length - 1)
            throw new AiToolSyncException("同步令牌格式无效（应为 atsync_<keyId>.<secret>）");

        Uri baseUri = ValidateBaseUrl(baseUrl);
        byte[] bodyBytes = payload is null
            ? Array.Empty<byte>()
            : JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);

        var targetUri = new Uri(baseUri, relativePathAndQuery);
        string signedPathAndQuery = targetUri.PathAndQuery;
        string timestamp = _now().ToUnixTimeSeconds().ToString();
        string nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        string signature = ComputeSignatureHex(token, method.Method, signedPathAndQuery, timestamp, nonce, bodyBytes);

        using var req = new HttpRequestMessage(method, targetUri);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.TryAddWithoutValidation("X-Sync-Timestamp", timestamp);
        req.Headers.TryAddWithoutValidation("X-Sync-Nonce", nonce);
        req.Headers.TryAddWithoutValidation("X-Sync-Signature", signature);
        if (!string.IsNullOrWhiteSpace(clientId))
            req.Headers.TryAddWithoutValidation("X-Sync-Client-Id", clientId.Trim());

        if (payload is not null)
        {
            req.Content = new ByteArrayContent(bodyBytes);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        HttpClient client = _httpClientFactory();
        using var resp = await client.SendAsync(req, ct).ConfigureAwait(false);
        string raw = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        ApiEnvelope<T>? env = null;
        try
        {
            env = JsonSerializer.Deserialize<ApiEnvelope<T>>(raw, JsonOptions);
        }
        catch
        {
            // 非 JSON 错误体按状态码报错
        }

        if (!resp.IsSuccessStatusCode || env is null || !env.Success)
        {
            string msg = !string.IsNullOrWhiteSpace(env?.Message)
                ? env.Message!
                : $"AI-Tool 返回 HTTP {(int)resp.StatusCode}";
            SyncActiveLeaseDto? conflictHolder = null;
            if (string.Equals(env?.ErrorCode, "lease_conflict", StringComparison.OrdinalIgnoreCase))
                conflictHolder = TryExtractConflictHolder(raw);
            throw new AiToolSyncException(msg, (int)resp.StatusCode, env?.ErrorCode, conflictHolder);
        }

        if (env.Data is null)
            throw new AiToolSyncException("AI-Tool 返回空数据", (int)resp.StatusCode);

        return env.Data;
    }

    private static SyncActiveLeaseDto? TryExtractConflictHolder(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                return null;
            if (data.TryGetProperty("activeLease", out var holder) && holder.ValueKind == JsonValueKind.Object)
                return JsonSerializer.Deserialize<SyncActiveLeaseDto>(holder.GetRawText(), JsonOptions);
            return JsonSerializer.Deserialize<SyncActiveLeaseDto>(data.GetRawText(), JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    private sealed class ApiEnvelope<T>
    {
        [JsonPropertyName("success")] public bool Success { get; set; }
        [JsonPropertyName("data")] public T? Data { get; set; }
        [JsonPropertyName("message")] public string? Message { get; set; }
        [JsonPropertyName("errorCode")] public string? ErrorCode { get; set; }
    }

    private sealed class CodexAccountsEnvelope
    {
        [JsonPropertyName("accounts")] public List<SyncCodexAccountDto>? Accounts { get; set; }
    }

    private sealed class GoogleAccountsEnvelope
    {
        [JsonPropertyName("accounts")] public List<SyncGoogleAccountDto>? Accounts { get; set; }
    }
}
