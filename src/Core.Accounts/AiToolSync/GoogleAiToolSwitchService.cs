using System.Globalization;
using System.Text.Json;
using Core.Accounts.Models;
using Core.Accounts.OAuth;
using Core.Accounts.Storage;
using Core.Accounts.Switching;
using Core.Common.Config;
using Core.Common.Io;
using Core.Common.Logging;

namespace Core.Accounts.AiToolSync;

public sealed class GoogleSyncTimelineEntry
{
    public DateTimeOffset SwitchedAtUtc { get; set; }
    public string AiToolAccountId { get; set; } = "";
    public string LinkedSiteId { get; set; } = "";
    public string? Email { get; set; }
    public string? DisplayName { get; set; }
    public string? DeviceProfileFingerprint { get; set; }
}

public sealed record GoogleAiToolSwitchResult(
    bool Success,
    string Message,
    bool ProxyDisabledByLease,
    string? FingerprintShort,
    string? Email);

public sealed record LocalDeviceProfileSyncSummary(
    int Matched,
    int Bound,
    int AlreadyBound,
    int SkippedNoLocalProfile,
    int Failed);

/// <summary>
/// AI-Tool 托管 Antigravity (Google) 账号的本地安全切号与指纹隔离守护服务：
/// 1. 严格遵循「一账号一固定设备指纹」原则：优先保留老号原指纹上报固化至 AI-Tool，切号时把 AI-Tool 下发的专属 4 元组指纹随凭据原子写入本地；
/// 2. 复用 SwitchService.SwitchAllInstalledAsync（先关运行中客户端释放锁 → 写入专属指纹与凭据 → 仅重开原已打开程序），防串号与防风控；
/// 3. 维护 google-timeline.json 切号时间线，支撑本机 Antigravity 调用日志精准归属回传 AI-Tool。
/// </summary>
public sealed class GoogleAiToolSwitchService
{
    private static readonly JsonSerializerOptions TimelineJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _timelinePath;
    private readonly object _gate = new();
    private List<GoogleSyncTimelineEntry> _timeline = new();

    public GoogleAiToolSwitchService(string dataDirectory)
    {
        _timelinePath = Path.Combine(dataDirectory, "google-timeline.json");
        LoadTimeline();
    }

    public string TimelinePath => _timelinePath;

    /// <summary>
    /// 切号前置老号指纹保护：若 AI-Tool 中该账号尚未绑定设备指纹，但本地 AccountStore 已有同邮箱账号且带有原指纹，
    /// 则先将本地原指纹安全固化到 AI-Tool（force=false），避免老号被分配新指纹触发风控。
    /// </summary>
    public async Task<bool> TryPreserveLegacyLocalFingerprintAsync(
        SyncGoogleAccountDto remoteAccount,
        AccountStore accountStore,
        AiToolSyncClient client,
        string baseUrl,
        string plainToken,
        string? clientId,
        CancellationToken ct = default)
    {
        if (remoteAccount.HasDeviceProfile || string.IsNullOrWhiteSpace(remoteAccount.Email))
            return false;

        var localMatch = accountStore.ListAll().FirstOrDefault(a =>
            string.Equals(a.Email, remoteAccount.Email, StringComparison.OrdinalIgnoreCase)
            && a.DeviceProfile is not null);
        if (localMatch?.DeviceProfile is null)
            return false;

        try
        {
            var res = await client.BindGoogleDeviceProfileAsync(
                baseUrl, plainToken, clientId, remoteAccount.Id, localMatch.DeviceProfile, force: false, ct).ConfigureAwait(false);
            if (res.Updated)
            {
                AppLog.Info($"[google-sync] 已自动保留老号 {remoteAccount.Email} 的本地设备指纹（#{res.DeviceProfileFingerprint}）并固化至 AI-Tool");
                return true;
            }
        }
        catch (AiToolSyncException ex) when (ex.StatusCode == 409)
        {
            // 服务端已有指纹，安全忽略
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[google-sync] 预绑定老号指纹失败（将继续使用服务端指纹）：{ex.Message}");
        }
        return false;
    }

    /// <summary>批量将本地已有老号的设备指纹原样同步绑定至 AI-Tool（仅填补远端空缺，不覆盖已有指纹）。</summary>
    public async Task<LocalDeviceProfileSyncSummary> SyncLocalDeviceProfilesToAiToolAsync(
        IReadOnlyList<SyncGoogleAccountDto> remoteAccounts,
        AccountStore accountStore,
        AiToolSyncClient client,
        string baseUrl,
        string plainToken,
        string? clientId,
        CancellationToken ct = default)
    {
        var localByEmail = new Dictionary<string, Account>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in accountStore.ListAll())
        {
            if (!string.IsNullOrWhiteSpace(a.Email))
                localByEmail[a.Email.Trim()] = a;
        }

        int matched = 0, bound = 0, alreadyBound = 0, skippedNoLocal = 0, failed = 0;
        foreach (var remote in remoteAccounts)
        {
            if (string.IsNullOrWhiteSpace(remote.Email)) continue;
            if (!localByEmail.TryGetValue(remote.Email.Trim(), out var local))
                continue;
            matched++;
            if (local.DeviceProfile is null)
            {
                skippedNoLocal++;
                continue;
            }
            if (remote.HasDeviceProfile)
            {
                alreadyBound++;
                continue;
            }
            try
            {
                var res = await client.BindGoogleDeviceProfileAsync(
                    baseUrl, plainToken, clientId, remote.Id, local.DeviceProfile, force: false, ct).ConfigureAwait(false);
                if (res.Updated) bound++;
                else alreadyBound++;
            }
            catch (AiToolSyncException ex) when (ex.StatusCode == 409)
            {
                alreadyBound++;
            }
            catch (Exception ex)
            {
                failed++;
                AppLog.Warn($"[google-sync] 同步 {remote.Email} 本地指纹失败：{ex.Message}");
            }
        }
        return new LocalDeviceProfileSyncSummary(matched, bound, alreadyBound, skippedNoLocal, failed);
    }

    /// <summary>
    /// 将 AI-Tool 下发的 Google 凭据与专属设备指纹安全应用到本地所有已安装 Antigravity 客户端。
    /// </summary>
    public async Task<GoogleAiToolSwitchResult> ApplyLeaseAsync(
        SyncGoogleLeaseDto lease,
        AccountStore accountStore,
        SwitchService switchService,
        AppConfig config,
        CancellationToken ct = default)
    {
        if (lease is null || string.IsNullOrWhiteSpace(lease.AccessToken))
            return new GoogleAiToolSwitchResult(false, "AI-Tool 租约缺少有效的 access_token", false, null, null);

        string email = (lease.Email ?? "").Trim();
        if (string.IsNullOrWhiteSpace(email))
            return new GoogleAiToolSwitchResult(false, "AI-Tool 租约缺少账号邮箱", false, null, null);

        DeviceProfile? boundProfile = lease.DeviceProfile is { IsValid: true } dp
            ? dp.ToDeviceProfile()
            : null;

        // 复用或创建本地 Account 实体（保留已有本地优先级与自定义备注，统一采用 AI-Tool 权威令牌与专属设备指纹）
        var existing = accountStore.ListAll().FirstOrDefault(a =>
            string.Equals(a.Email, email, StringComparison.OrdinalIgnoreCase));

        long nowSec = Account.NowSec();
        long expirySec = nowSec + 3500;
        if (!string.IsNullOrWhiteSpace(lease.TokenExpiresAt)
            && DateTimeOffset.TryParse(lease.TokenExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsedExp))
            expirySec = parsedExp.ToUnixTimeSeconds();

        var account = existing is not null ? existing.DeepClone() : new Account
        {
            Id = Guid.NewGuid().ToString(),
            Email = email,
            Name = string.IsNullOrWhiteSpace(lease.DisplayName) ? email : lease.DisplayName,
            CreatedAt = nowSec,
        };

        account.Email = email;
        if (string.IsNullOrWhiteSpace(account.Name))
            account.Name = string.IsNullOrWhiteSpace(lease.DisplayName) ? email : lease.DisplayName;
        if (!string.IsNullOrWhiteSpace(lease.SubscriptionTier))
            account.SubscriptionTier = SubscriptionTier.Resolve(lease.SubscriptionTier);
        account.Disabled = false;
        account.DisabledReason = null;
        account.DisabledAt = null;

        account.Token ??= new TokenData();
        account.Token.Email = email;
        account.Token.AccessToken = lease.AccessToken;
        if (!string.IsNullOrWhiteSpace(lease.RefreshToken))
            account.Token.RefreshToken = lease.RefreshToken;
        account.Token.ExpiryTimestamp = expirySec;
        account.Token.ExpiresIn = Math.Max(60, expirySec - nowSec);
        account.Token.TokenType = "Bearer";
        account.Token.OauthClientKey = OAuthClients.PersonalKey;
        if (!string.IsNullOrWhiteSpace(lease.ProjectId))
            account.Token.ProjectId = lease.ProjectId;

        if (boundProfile is not null)
            account.DeviceProfile = boundProfile;
        else if (account.DeviceProfile is null)
            account.DeviceProfile = DeviceFingerprintService.Generate();

        // 先落盘保证 SwitchService / 侧栏当前账号与指纹一致
        accountStore.Save(account);

        var switchResult = await switchService.SwitchAllInstalledAsync(account, ct).ConfigureAwait(false);
        if (!switchResult.Success)
            return new GoogleAiToolSwitchResult(false, switchResult.Message, lease.ProxyDisabledByLease, ShortFp(account.DeviceProfile), email);

        string fpShort = ShortFp(account.DeviceProfile);
        RecordTimelineEntry(new GoogleSyncTimelineEntry
        {
            SwitchedAtUtc = DateTimeOffset.UtcNow,
            AiToolAccountId = lease.Id,
            LinkedSiteId = lease.LinkedSiteId,
            Email = email,
            DisplayName = lease.DisplayName,
            DeviceProfileFingerprint = fpShort,
        });

        config.AiToolSync ??= new AiToolSyncConfig();
        config.AiToolSync.CurrentGoogleAiToolAccountId = lease.Id;
        config.AiToolSync.CurrentGoogleLinkedSiteId = lease.LinkedSiteId;
        config.AiToolSync.CurrentGoogleEmail = email;

        var extras = new List<string>();
        if (!string.IsNullOrEmpty(fpShort))
            extras.Add($"独立指纹 #{fpShort}");
        if (lease.ProxyDisabledByLease)
            extras.Add("已自动停用 AI-Tool 代理池防撞车");
        else if (!lease.ProxyEnabled)
            extras.Add("桌面独占模式");
        else
            extras.Add("⚠ AI-Tool 代理池仍启用，建议开启桌面独占");

        string finalMsg = $"{switchResult.Message} · {string.Join(" · ", extras)}";
        AppLog.Info($"[google-sync] {finalMsg} (aiToolAccountId={lease.Id})");
        return new GoogleAiToolSwitchResult(true, finalMsg, lease.ProxyDisabledByLease, fpShort, email);
    }

    public void RecordTimelineEntry(GoogleSyncTimelineEntry entry)
    {
        lock (_gate)
        {
            _timeline.Add(entry);
            _timeline = _timeline.OrderBy(e => e.SwitchedAtUtc).ToList();
            if (_timeline.Count > 500)
                _timeline.RemoveRange(0, _timeline.Count - 500);
            SaveTimelineLocked();
        }
    }

    public GoogleSyncTimelineEntry? GetLatestTimelineEntry()
    {
        lock (_gate) return _timeline.Count > 0 ? _timeline[^1] : null;
    }

    public GoogleSyncTimelineEntry? ResolveAccountAt(DateTimeOffset eventUtc)
    {
        lock (_gate)
        {
            if (_timeline.Count == 0) return null;
            for (int i = _timeline.Count - 1; i >= 0; i--)
            {
                if (_timeline[i].SwitchedAtUtc <= eventUtc.AddSeconds(5))
                    return _timeline[i];
            }
            return null;
        }
    }

    private static string ShortFp(DeviceProfile? p)
    {
        if (p is null || string.IsNullOrWhiteSpace(p.MachineId)) return "";
        string clean = p.MachineId.Replace("-", "");
        return clean.Length > 8 ? clean[..8] : clean;
    }

    private void LoadTimeline()
    {
        lock (_gate)
        {
            _timeline.Clear();
            if (!File.Exists(_timelinePath)) return;
            try
            {
                var loaded = JsonSerializer.Deserialize<List<GoogleSyncTimelineEntry>>(File.ReadAllText(_timelinePath), TimelineJson);
                if (loaded is { Count: > 0 })
                    _timeline.AddRange(loaded.OrderBy(e => e.SwitchedAtUtc));
            }
            catch { /* ignore */ }
        }
    }

    private void SaveTimelineLocked()
    {
        try
        {
            var dir = Path.GetDirectoryName(_timelinePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            AtomicFile.WriteText(_timelinePath, JsonSerializer.Serialize(_timeline, TimelineJson));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[google-sync] 保存 Google 切号时间线失败：{ex.Message}");
        }
    }
}
