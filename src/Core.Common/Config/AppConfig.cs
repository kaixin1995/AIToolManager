using System.Text.Json.Serialization;

namespace Core.Common.Config;

public class AppConfig
{
    public string Language { get; set; } = "zh-CN";
    public string Theme { get; set; } = "dark";          // dark | light
    public AutoRefreshConfig AutoRefresh { get; set; } = new();
    public SwitchConfig Switch { get; set; } = new();
    public ClientPathsConfig Paths { get; set; } = new();
    public GeneralConfig General { get; set; } = new();
    public ProxySectionConfig Proxy { get; set; } = new();
    public UserAgentConfig UserAgent { get; set; } = new();
    public QuickLaunchConfig QuickLaunch { get; set; } = new();
    public AiToolSyncConfig AiToolSync { get; set; } = new();
    public QuotaWarmupConfig QuotaWarmup { get; set; } = new();
    public ToolUpdatesConfig ToolUpdates { get; set; } = new();
    public AutoSwitchConfig AutoSwitch { get; set; } = new();
}

public class AutoRefreshConfig
{
    public bool Enabled { get; set; } = true;
    public int IntervalMinutes { get; set; } = 5;
    public int Concurrency { get; set; } = 5;
    public int SlideDelayMs { get; set; } = 200;
}

public class SwitchConfig
{
    // 各目标端独立记忆的当前账号 ID（对齐 AM current_{classic,ide,agy}_account_id）
    public string? CurrentClassicAccountId { get; set; }
    public string? CurrentIdeAccountId { get; set; }
    public string? CurrentAgyAccountId { get; set; }

    /// <summary>桌面端/IDE 运行中优先尝试无感热切号；当热切未命中子进程或超时未拉起时，是否自动重启目标客户端兜底。</summary>
    public bool AutoRestartOnHotSwitchFail { get; set; } = true;
}

public class ClientPathsConfig
{
    public string? IdeExecutable { get; set; }
    public string? CliExecutable { get; set; }
    public string? ClassicExecutable { get; set; }
}

public class GeneralConfig
{
    public bool AutoStart { get; set; }
    public bool QuietStart { get; set; }
    public bool AutoStartProxy { get; set; }

    /// <summary>运行日志、代理流量明细、额度观测样本与用量明细的保留天数（默认 30 天，支持 1 ~ 365 自定义）。</summary>
    public int DataRetentionDays { get; set; } = 30;

    public int EffectiveDataRetentionDays => Math.Clamp(DataRetentionDays <= 0 ? 30 : DataRetentionDays, 1, 365);
}

public class ProxySectionConfig
{
    public bool Enabled { get; set; }
    public UpstreamProxyConfig Upstream { get; set; } = new();
    public DnsConfig Dns { get; set; } = new();
    public FilterConfig Filters { get; set; } = new();
    public ProxyTargetsConfig Targets { get; set; } = new();
    public string ActiveRuleSetId { get; set; } = "builtin-antigravity";
    public List<RuleSetConfig> RuleSets { get; set; } = new();

    /// <summary>
    /// 本程序自身（OAuth 登录、Token 刷新、配额拉取）的出站代理模式（完全可选，非强制）：
    /// "system"（默认，自动跟随系统代理，无系统代理时直连）| "upstream"（经由上方配置的上游 SOCKS5 代理）| "direct"（强制直连，忽略系统与上游代理）。
    /// </summary>
    public string? SelfProxyMode { get; set; }

    /// <summary>兼容旧版配置字段；与 SelfProxyMode == "upstream" 保持双向同步。</summary>
    public bool ManageThroughProxy { get; set; }

    /// <summary>默认本地混合中转桥监听端口（避开常见代理端口与 49152~65535 动态端口池，冲突时自动回退空闲端口）。</summary>
    public const int DefaultLocalRelayPort = 27890;

    /// <summary>进程代理运行期间是否启用健康监测与断线自动重连（默认开启）。</summary>
    public bool AutoReconnect { get; set; } = true;

    /// <summary>从本软件启动受控 AI 客户端时，强制注入进程级代理环境指向本地混合监控桥（覆盖系统代理，防止旁路偷连）。</summary>
    public bool ForceHijackAppProxy { get; set; } = true;

    /// <summary>
    /// 本地混合中转桥期望固定监听端口（默认 27890；端口被占用或受系统保留时自动回退随机空闲端口）。
    /// 保持端口稳定可避免看门狗重连、规则热重载或重启管理器后，已启动的强接管 AI 客户端断网。
    /// </summary>
    public int LocalRelayPort { get; set; } = DefaultLocalRelayPort;

    [JsonIgnore]
    public int EffectiveLocalRelayPort => LocalRelayPort is > 0 and <= 65535 ? LocalRelayPort : DefaultLocalRelayPort;

    [JsonIgnore]
    public string EffectiveSelfProxyMode => SelfProxyModes.Normalize(SelfProxyMode, ManageThroughProxy);

    public void SetSelfProxyMode(string? mode)
    {
        var normalized = SelfProxyModes.Normalize(mode, ManageThroughProxy);
        SelfProxyMode = normalized;
        ManageThroughProxy = normalized == SelfProxyModes.Upstream;
    }

    public static RuleSetConfig[] BuildDefaults() => new[] { BuiltinRules.Antigravity, BuiltinRules.BypassUpdaters };
}

/// <summary>本程序自身出站代理模式常量与归一化工具。</summary>
public static class SelfProxyModes
{
    public const string System = "system";
    public const string Upstream = "upstream";
    public const string Direct = "direct";

    public static string Normalize(string? mode, bool legacyManageThroughProxy = false)
    {
        if (string.IsNullOrWhiteSpace(mode))
            return legacyManageThroughProxy ? Upstream : System;

        return mode.Trim().ToLowerInvariant() switch
        {
            Upstream => Upstream,
            Direct => Direct,
            System => System,
            _ => legacyManageThroughProxy ? Upstream : System,
        };
    }
}

/// <summary>
/// 进程代理目标客户端配置：支持 Antigravity / Codex 共 4 个桌面端与 CLI 的独立开关及手动路径覆写。
/// 路径留空时自动扫描本机安装；若便携版/自定义目录未扫到，可手动指定 .exe 或安装目录。
/// </summary>
public class ProxyTargetsConfig
{
    public bool ProxyDesktop { get; set; } = true;
    public string? DesktopPath { get; set; }

    public bool ProxyCli { get; set; } = true;
    public string? CliPath { get; set; }

    public bool ProxyCodexDesktop { get; set; } = false;
    public string? CodexDesktopPath { get; set; }

    public bool ProxyCodexCli { get; set; } = false;
    public string? CodexCliPath { get; set; }

    public int CountEnabled()
    {
        int count = 0;
        if (ProxyDesktop) count++;
        if (ProxyCli) count++;
        if (ProxyCodexDesktop) count++;
        if (ProxyCodexCli) count++;
        return count;
    }

    public List<string> GetEnabledDisplayNames()
    {
        var list = new List<string>(4);
        if (ProxyDesktop) list.Add("Antigravity Desktop");
        if (ProxyCli) list.Add("agy CLI");
        if (ProxyCodexDesktop) list.Add("Codex Desktop");
        if (ProxyCodexCli) list.Add("Codex CLI");
        return list;
    }
}

public class UpstreamProxyConfig
{
    public string Type { get; set; } = "socks5";
    public string Host { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 1080;
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
}

public class DnsConfig
{
    public bool DnsProxy { get; set; } = true;
    /// <summary>启用内置本地 DNS 中转桥（UDP→TCP/DoH）：彻底摆脱对上游 UDP 转发的依赖，同时兼容 HTTP 上游代理。</summary>
    public bool UseTcpRelay { get; set; } = true;
    public string DnsHost { get; set; } = "1.1.1.1";
    public string DnsPort { get; set; } = "53";
}

public class FilterConfig
{
    public bool Loopback { get; set; } = false;   // false = 放行回环（防死循环，对齐 netch 默认）
    public bool Intranet { get; set; } = false;   // false = 放行局域网（避免误拦内网路由器 DNS 与内网服务）
    public bool Parent { get; set; } = true;
    public bool Icmp { get; set; } = true;
    public int IcmpDelayMs { get; set; } = 10;
}

public class RuleSetConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public List<string> Handle { get; set; } = new();
    public List<string> Bypass { get; set; } = new();
    public bool IsBuiltin { get; set; }
    public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Id : Name;
}

/// <summary>内置规则组（默认配置）。</summary>
public static class BuiltinRules
{
    public const string AntigravityId = "builtin-antigravity";
    public const string BypassUpdatersId = "builtin-bypass-updaters";

    public static RuleSetConfig Antigravity => new()
    {
        Id = AntigravityId,
        Name = "Antigravity",
        IsBuiltin = true,
        Handle = new List<string>
        {
            @"\\Antigravity\\.*",
            @"language_server(\.exe)?$",
            @"(^|\\)agy(\.exe)?$",
        },
        Bypass = new List<string>(),
    };

    public static RuleSetConfig BypassUpdaters => new()
    {
        Id = BypassUpdatersId,
        Name = "Bypass Updaters（示例：绕过更新器）",
        IsBuiltin = true,
        Handle = new List<string>(),
        Bypass = new List<string> { @"\\update|updater" },
    };
}

public class UserAgentConfig
{
    /// <summary>用户自定义 UA（null = 使用内置基线）。版本与 CL 必须成对同源。</summary>
    public string? Override { get; set; }
    public string? Saved { get; set; }
}

/// <summary>AI-Tool 安全同步配置（拉取 Codex / Google 凭据、本地切号与回传调用日志）。</summary>
public class AiToolSyncConfig
{
    public const string DefaultBaseUrl = "";

    /// <summary>是否启用 AI-Tool 同步与后台日志回传。</summary>
    public bool Enabled { get; set; }

    /// <summary>AI-Tool 服务端基地址（由用户自行配置，公网地址强制使用 HTTPS）。</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;

    /// <summary>DPAPI CurrentUser 加密后的同步令牌（前缀 "dpapi:"），绝不明文写入 config.json。</summary>
    public string? ProtectedSyncToken { get; set; }

    /// <summary>服务端下发/确认的客户端 ID（可选，随 X-Sync-Client-Id 一起校验）。</summary>
    public string? ClientId { get; set; }

    /// <summary>本机持久化唯一设备标识（自动生成 32 位 GUID，即使多台电脑复用同一 AI-Tool 令牌也能区分不同机器）。</summary>
    public string? DeviceId { get; set; }

    public string EnsureDeviceId()
    {
        if (string.IsNullOrWhiteSpace(DeviceId))
            DeviceId = Guid.NewGuid().ToString("N");
        return DeviceId;
    }

    public string EffectiveDeviceName
    {
        get
        {
            var name = Environment.MachineName;
            return string.IsNullOrWhiteSpace(name) ? "Windows-PC" : name.Trim();
        }
    }

    /// <summary>是否自动采集本地 ~/.codex/sessions 调用日志并幂等回传至 AI-Tool。</summary>
    public bool AutoUploadCodexUsage { get; set; } = true;

    /// <summary>是否自动监测 ~/.codex/auth.json 本地轮换并回推 AI-Tool。</summary>
    public bool AutoReportCredentialRotation { get; set; } = true;

    /// <summary>Codex 切号若未命中热重载，是否自动重启运行中的 Codex Desktop。</summary>
    public bool AutoRestartCodexDesktopOnSwitch { get; set; } = true;

    /// <summary>最近一次在本机切号激活的 AI-Tool Codex 账号信息（仅用于界面状态展示与时间线兜底）。</summary>
    public string? CurrentCodexAccountId { get; set; }
    public string? CurrentCodexLinkedSiteId { get; set; }
    public string? CurrentCodexEmail { get; set; }
    public string? CurrentCodexWorkspaceId { get; set; }

    /// <summary>从 AI-Tool 切换 Antigravity 账号时启用「桌面独占」（原子停用 AI-Tool 代理调度，杜绝双端并发撞车封号）。</summary>
    public bool ExclusiveDesktopGoogleLease { get; set; } = true;

    /// <summary>是否自动采集本机 Antigravity 对话调用日志并幂等回传至 AI-Tool。</summary>
    public bool AutoUploadGoogleUsage { get; set; } = true;

    /// <summary>最近一次通过 AI-Tool 切号激活的 Antigravity (Google) 账号信息。</summary>
    public string? CurrentGoogleAiToolAccountId { get; set; }
    public string? CurrentGoogleLinkedSiteId { get; set; }
    public string? CurrentGoogleEmail { get; set; }
}

/// <summary>账号定时唤醒 / 额度预热配置（先支持 Antigravity，预留 Codex 扩展槽位）。</summary>
public class QuotaWarmupConfig
{
    public AntigravityWarmupConfig Antigravity { get; set; } = new();
    public CodexWarmupConfig Codex { get; set; } = new();

    public void EnsureNormalized()
    {
        Antigravity ??= new AntigravityWarmupConfig();
        Antigravity.EnsureNormalized();
        Codex ??= new CodexWarmupConfig();
        Codex.EnsureNormalized();
    }
}

/// <summary>Antigravity 定时唤醒（额度预热）配置，通过独立凭证隔离的 agy CLI 执行轻量算术问答。</summary>
public class AntigravityWarmupConfig
{
    public const string DefaultTargetModel = "gemini-4-hydrogen-low";
    public const string DefaultScheduledTimes = "08:30, 13:15, 18:00";
    public const string ScopeDesktopOnly = "desktop-only";
    public const string ScopeSelected = "selected";
    public const string ScopeAll = "all";

    /// <summary>后台定时唤醒总开关（默认关闭，用户按需启用）。</summary>
    public bool Enabled { get; set; }

    /// <summary>唤醒请求使用的指定模型 ID（默认最低成本轻量模型）。</summary>
    public string TargetModel { get; set; } = DefaultTargetModel;

    /// <summary>检测到周限额重置 / 恢复满额时自动触发一次轻量唤醒以启动新周期计时。</summary>
    public bool TriggerOnWeeklyReset { get; set; } = true;

    /// <summary>检测到 5H 限额重置 / 恢复满额时自动触发一次轻量唤醒。</summary>
    public bool TriggerOnFiveHourReset { get; set; }

    /// <summary>启用周期轮询触发（默认每 270 分钟 + 0~10 分钟随机抖动，即 4h30~4h40m 一轮）。</summary>
    public bool EnableIntervalPolling { get; set; } = true;

    /// <summary>周期轮询基础间隔（分钟，范围 30~10080，默认 270 = 4小时30分）。</summary>
    public int IntervalMinutes { get; set; } = 270;

    /// <summary>每轮周期轮询叠加的随机抖动上限（分钟，范围 0~120，默认 10 = +0~10分钟）。</summary>
    public int JitterMinutes { get; set; } = 10;

    /// <summary>仅当目标账号额度处于重置/满额（>=99%）时才在周期轮询中发送请求（避免无谓消耗已开工账号）。</summary>
    public bool IntervalOnlyWhenResetOrFull { get; set; }

    /// <summary>启用每日固定定时时间点（本地时区 HH:mm，逗号分隔）。</summary>
    public bool EnableScheduledTimes { get; set; }

    /// <summary>每日定时时间列表，如 "08:30, 13:15, 18:00"。</summary>
    public string ScheduledTimes { get; set; } = DefaultScheduledTimes;

    /// <summary>账号范围："desktop-only"（默认，AI-Tool 模式下仅桌面独占/非代理池账号）| "selected" | "all"。</summary>
    public string AccountScope { get; set; } = ScopeDesktopOnly;

    /// <summary>当 AccountScope == "selected" 时勾选的账号 ID 列表。</summary>
    public List<string> SelectedAccountIds { get; set; } = new();

    /// <summary>同一账号两次自动唤醒的最小冷却间隔（分钟，防重置边界死循环）。</summary>
    public int CooldownMinutes { get; set; } = 60;

    /// <summary>一轮内多账号串行执行之间的错峰延迟（秒）。</summary>
    public int AccountStaggerSeconds { get; set; } = 10;

    /// <summary>单次 agy CLI 唤醒请求超时（秒）。</summary>
    public int RequestTimeoutSeconds { get; set; } = 90;

    /// <summary>唤醒成功后延迟数秒自动刷新一次该账号远端额度，用于确认新周期已启动。</summary>
    public bool RefreshQuotaAfterWarmup { get; set; } = true;

    public void EnsureNormalized()
    {
        if (string.IsNullOrWhiteSpace(TargetModel))
            TargetModel = DefaultTargetModel;
        TargetModel = TargetModel.Trim();

        IntervalMinutes = Math.Clamp(IntervalMinutes <= 0 ? 270 : IntervalMinutes, 30, 10080);
        JitterMinutes = Math.Clamp(JitterMinutes < 0 ? 0 : JitterMinutes, 0, 120);
        CooldownMinutes = Math.Clamp(CooldownMinutes < 5 ? 5 : CooldownMinutes, 5, 1440);
        AccountStaggerSeconds = Math.Clamp(AccountStaggerSeconds < 0 ? 0 : AccountStaggerSeconds, 0, 300);
        RequestTimeoutSeconds = Math.Clamp(RequestTimeoutSeconds < 15 ? 15 : RequestTimeoutSeconds, 15, 300);

        var scope = AccountScope?.Trim().ToLowerInvariant();
        AccountScope = scope is ScopeSelected or ScopeAll ? scope : ScopeDesktopOnly;

        SelectedAccountIds ??= new List<string>();
        ScheduledTimes ??= DefaultScheduledTimes;
    }
}

/// <summary>Codex 定时唤醒配置槽位（结构预留，后续按同一套调度框架接入）。</summary>
public class CodexWarmupConfig
{
    public bool Enabled { get; set; }
    public string TargetModel { get; set; } = "";
    public bool TriggerOnWeeklyReset { get; set; } = true;
    public bool TriggerOnFiveHourReset { get; set; }
    public bool EnableIntervalPolling { get; set; } = true;
    public int IntervalMinutes { get; set; } = 270;
    public int JitterMinutes { get; set; } = 10;
    public bool EnableScheduledTimes { get; set; }
    public string ScheduledTimes { get; set; } = "08:30, 13:15, 18:00";
    public string AccountScope { get; set; } = AntigravityWarmupConfig.ScopeDesktopOnly;
    public List<string> SelectedAccountIds { get; set; } = new();

    public void EnsureNormalized()
    {
        TargetModel ??= "";
        IntervalMinutes = Math.Clamp(IntervalMinutes <= 0 ? 270 : IntervalMinutes, 30, 10080);
        JitterMinutes = Math.Clamp(JitterMinutes < 0 ? 0 : JitterMinutes, 0, 120);
        ScheduledTimes ??= "08:30, 13:15, 18:00";
        SelectedAccountIds ??= new List<string>();
    }
}

/// <summary>AI 工具安装与版本升级检查配置。</summary>
public class ToolUpdatesConfig
{
    /// <summary>是否在后台低频静默检查各 AI 工具版本更新。</summary>
    public bool AutoCheckEnabled { get; set; } = true;

    /// <summary>自动检查间隔（小时，范围 1~168，默认 12 小时）。</summary>
    public int CheckIntervalHours { get; set; } = 12;

    /// <summary>上次完成检查的 UTC 时间（ISO-8601）。</summary>
    public string? LastCheckedUtc { get; set; }

    public void EnsureNormalized()
    {
        CheckIntervalHours = Math.Clamp(CheckIntervalHours <= 0 ? 12 : CheckIntervalHours, 1, 168);
    }
}

/// <summary>Antigravity 低额度自动切号配置（严格遵循独占防封号守卫）。</summary>
public class AutoSwitchConfig
{
    public bool Enabled { get; set; }
    public int Gemini5hThresholdPct { get; set; } = 15;
    public int GeminiWeeklyThresholdPct { get; set; } = 10;
    public int MinTargetRemainingPct { get; set; } = 30;
    public int CooldownMinutes { get; set; } = 10;
    public bool AllowTakeoverProxyPoolAccount { get; set; }

    public void EnsureNormalized()
    {
        Gemini5hThresholdPct = Math.Clamp(Gemini5hThresholdPct <= 0 ? 15 : Gemini5hThresholdPct, 1, 95);
        GeminiWeeklyThresholdPct = Math.Clamp(GeminiWeeklyThresholdPct < 0 ? 0 : GeminiWeeklyThresholdPct, 0, 95);
        MinTargetRemainingPct = Math.Clamp(MinTargetRemainingPct <= 0 ? 30 : MinTargetRemainingPct, 5, 100);
        CooldownMinutes = Math.Clamp(CooldownMinutes <= 0 ? 10 : CooldownMinutes, 1, 1440);
    }
}

/// <summary>左侧边栏多品牌快速启动配置（持久化在 config.json，支持自由配置品牌小卡片与启动项数量）。</summary>
public class QuickLaunchConfig
{
    public List<QuickLaunchBrandConfig> Brands { get; set; } = new();

    /// <summary>若配置为空（首次升级或全新安装），自动填充内置的 Antigravity / Codex 两个默认品牌卡片，并清理旧版内置 Claude 卡片。</summary>
    public void EnsureInitialized()
    {
        Brands ??= new List<QuickLaunchBrandConfig>();
        Brands.RemoveAll(b =>
            (b.IsBuiltin && string.Equals(b.Id, "claude", StringComparison.OrdinalIgnoreCase))
            || (b.Items is { Count: > 0 } && b.Items.All(i =>
                string.Equals(i.BuiltinTargetKey, "claude-desktop", StringComparison.OrdinalIgnoreCase)
                || string.Equals(i.BuiltinTargetKey, "claude-cli", StringComparison.OrdinalIgnoreCase))));
        if (Brands.Count > 0) return;
        Brands.AddRange(BuildDefaultBrands());
    }

    public static List<QuickLaunchBrandConfig> BuildDefaultBrands() => new()
    {
        new QuickLaunchBrandConfig
        {
            Id = "antigravity",
            Name = "Antigravity",
            AccentColor = "#7C6CFF",
            Visible = true,
            IsBuiltin = true,
            Items = new List<QuickLaunchItemConfig>
            {
                new() { Id = "ag-desktop", Label = "桌面版", BuiltinTargetKey = "classic", IsCli = false, EnableProxyGuard = true, AutoAddProxyRule = false },
                new() { Id = "ag-ide", Label = "IDE", BuiltinTargetKey = "ide", IsCli = false, EnableProxyGuard = true, AutoAddProxyRule = false },
                new() { Id = "ag-cli", Label = "CLI", BuiltinTargetKey = "cli", IsCli = true, EnableProxyGuard = true, AutoAddProxyRule = false },
            },
        },
        new QuickLaunchBrandConfig
        {
            Id = "codex",
            Name = "Codex",
            AccentColor = "#10A37F",
            Visible = true,
            IsBuiltin = true,
            Items = new List<QuickLaunchItemConfig>
            {
                new() { Id = "codex-desktop", Label = "桌面版", BuiltinTargetKey = "codex-desktop", IsCli = false, EnableProxyGuard = true, AutoAddProxyRule = false },
                new() { Id = "codex-cli", Label = "CLI", BuiltinTargetKey = "codex-cli", IsCli = true, EnableProxyGuard = true, AutoAddProxyRule = false },
            },
        },
    };
}

public class QuickLaunchBrandConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Name { get; set; } = "新品牌";
    public string AccentColor { get; set; } = "#38BDF8";
    public bool Visible { get; set; } = true;
    public bool IsBuiltin { get; set; }
    public List<QuickLaunchItemConfig> Items { get; set; } = new();
}

public class QuickLaunchItemConfig
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public string Label { get; set; } = "桌面版";
    /// <summary>自定义可执行文件或脚本路径；内置项留空时自动跟随系统探测路径。</summary>
    public string? ExecutablePath { get; set; }
    public bool IsCli { get; set; }
    public bool EnableProxyGuard { get; set; } = true;
    /// <summary>是否自动把自定义项的路径合成到进程代理 Handle 拦截规则中。</summary>
    public bool AutoAddProxyRule { get; set; } = true;
    public string? ExtraArguments { get; set; }
    /// <summary>内置自动扫描绑定键（classic / ide / cli / codex-desktop / codex-cli）。</summary>
    public string? BuiltinTargetKey { get; set; }
}

public static class ProxyDefaults
{
    /// <summary>首次加载配置时确保内置规则组与子配置节点就绪（不覆盖用户修改）。</summary>
    public static void EnsureBuiltinRuleSets(AppConfig config)
    {
        config.Proxy ??= new ProxySectionConfig();
        config.Proxy.Upstream ??= new UpstreamProxyConfig();
        config.Proxy.Dns ??= new DnsConfig();
        config.Proxy.Filters ??= new FilterConfig();
        config.Proxy.Targets ??= new ProxyTargetsConfig();
        config.Proxy.RuleSets ??= new List<RuleSetConfig>();
        config.Proxy.SetSelfProxyMode(config.Proxy.EffectiveSelfProxyMode);
        config.QuickLaunch ??= new QuickLaunchConfig();
        config.QuickLaunch.EnsureInitialized();
        config.AiToolSync ??= new AiToolSyncConfig();
        config.QuotaWarmup ??= new QuotaWarmupConfig();
        config.QuotaWarmup.EnsureNormalized();
        config.ToolUpdates ??= new ToolUpdatesConfig();
        config.ToolUpdates.EnsureNormalized();
        config.AutoSwitch ??= new AutoSwitchConfig();
        config.AutoSwitch.EnsureNormalized();

        foreach (var builtin in new[] { BuiltinRules.Antigravity, BuiltinRules.BypassUpdaters })
        {
            if (!config.Proxy.RuleSets.Any(r => r.Id == builtin.Id))
            {
                config.Proxy.RuleSets.Add(builtin);
            }
        }
        if (!config.Proxy.RuleSets.Any(r => r.Id == config.Proxy.ActiveRuleSetId))
            config.Proxy.ActiveRuleSetId = BuiltinRules.AntigravityId;
    }
}
