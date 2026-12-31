using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Core.Common.Config;
using Core.Common.Discovery;
using Core.Common.Io;
using Core.Common.Logging;

namespace Core.Accounts.AiToolSync;

public sealed class CodexAuthDotJson
{
    [JsonPropertyName("auth_mode")] public string? AuthMode { get; set; }
    [JsonPropertyName("OPENAI_API_KEY")] public string? OpenAiApiKey { get; set; }
    [JsonPropertyName("tokens")] public CodexAuthTokens? Tokens { get; set; }
    [JsonPropertyName("last_refresh")] public string? LastRefresh { get; set; }
}

public sealed class CodexAuthTokens
{
    [JsonPropertyName("id_token")] public string IdToken { get; set; } = "";
    [JsonPropertyName("access_token")] public string AccessToken { get; set; } = "";
    [JsonPropertyName("refresh_token")] public string RefreshToken { get; set; } = "";
    [JsonPropertyName("account_id")] public string? AccountId { get; set; }
}

public sealed class CodexTimelineEntry
{
    public DateTimeOffset SwitchedAtUtc { get; set; }
    public string AiToolAccountId { get; set; } = "";
    public string LinkedSiteId { get; set; } = "";
    public string? Email { get; set; }
    public string? WorkspaceAccountId { get; set; }
    public string? DisplayName { get; set; }
    public string? LastKnownRefreshToken { get; set; }
    public string? LastKnownAccessToken { get; set; }
}

public sealed record CodexSwitchResult(
    bool Success,
    string Message,
    bool ConfigCleaned,
    bool RelaunchedDesktop,
    string? ActiveEmail,
    string? WorkspaceAccountId);

public sealed record CodexOfficialConfigStatus(
    bool Exists,
    bool IsPureOfficial,
    string? DetectedModelProvider,
    bool HasCustomCatalog);

public sealed record CodexDesktopProcessState(
    bool IsRunning,
    bool HasVisibleWindow,
    string? ExePath);

/// <summary>Codex Desktop 进程检测与启停控制抽象（便于测试隔离，并区分前台可见窗口与后台托盘驻留）。</summary>
public interface ICodexDesktopController
{
    CodexDesktopProcessState Inspect();
    Task<bool> RestartAsync(string? runningExe, AppConfig config, CancellationToken ct);
    Task<bool> StopBackgroundOnlyAsync(CancellationToken ct);
}

/// <summary>空实现：当 CodexLocalSwitchService 运行在隔离的 codexHomeOverride 目录时默认启用，绝不探测、终止或拉起宿主机真实 Codex Desktop。</summary>
public sealed class NoOpCodexDesktopController : ICodexDesktopController
{
    public static readonly NoOpCodexDesktopController Instance = new();
    public CodexDesktopProcessState Inspect() => new(false, false, null);
    public Task<bool> RestartAsync(string? runningExe, AppConfig config, CancellationToken ct) => Task.FromResult(false);
    public Task<bool> StopBackgroundOnlyAsync(CancellationToken ct) => Task.FromResult(false);
}

/// <summary>
/// 本地 Codex 切号与官方配置守护服务：
/// 1. 维护本地 Codex 账号切换时间线（codex-timeline.json），供日志回传精准归属到 AI-Tool 账号；
/// 2. 校验并可一键清理 ~/.codex/config.toml 中的非官方 custom provider；
/// 3. 原子写入 ~/.codex/auth.json（符合官方 codex_login AuthDotJson 格式），触发热重载，必要时平滑重启 Codex Desktop；
/// 4. 读取当前 ~/.codex/auth.json，用于检测本地是否触发了 OAuth refresh_token 轮换并回推 AI-Tool。
/// </summary>
public sealed class CodexLocalSwitchService
{
    private static readonly JsonSerializerOptions PrettyJson = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private static readonly JsonSerializerOptions TimelineJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    private readonly string _codexHome;
    private readonly string _timelinePath;
    private readonly ICodexDesktopController _desktopController;
    private readonly object _timelineGate = new();
    private List<CodexTimelineEntry> _timeline = new();

    public CodexLocalSwitchService(
        string dataDirectory,
        string? codexHomeOverride = null,
        ICodexDesktopController? desktopController = null)
    {
        bool isIsolatedHome = !string.IsNullOrWhiteSpace(codexHomeOverride);
        _codexHome = isIsolatedHome
            ? codexHomeOverride!
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
        _desktopController = desktopController
            ?? (isIsolatedHome ? NoOpCodexDesktopController.Instance : WindowsCodexDesktopController.Instance);
        _timelinePath = Path.Combine(dataDirectory, "codex-timeline.json");
        LoadTimeline();
    }

    public static int KillRunningCodexDesktopProcesses()
        => WindowsCodexDesktopController.KillCodexDesktopProcesses();

    public string CodexHome => _codexHome;
    public string AuthJsonPath => Path.Combine(_codexHome, "auth.json");
    public string ConfigTomlPath => Path.Combine(_codexHome, "config.toml");
    public string TimelinePath => _timelinePath;

    /// <summary>检查 ~/.codex/config.toml 是否处于纯官方配置（无 model_provider = "custom" 或自定义目录覆写）。</summary>
    public CodexOfficialConfigStatus InspectConfigStatus()
    {
        if (!File.Exists(ConfigTomlPath))
            return new CodexOfficialConfigStatus(false, true, null, false);
        try
        {
            string? provider = null;
            bool hasCatalog = false;
            bool inRoot = true;
            foreach (string raw in File.ReadLines(ConfigTomlPath))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line[0] == '#') continue;
                if (line[0] == '[')
                {
                    inRoot = false;
                    continue;
                }
                if (!inRoot) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line[..eq].Trim();
                string val = line[(eq + 1)..].Trim().Trim('"', '\'');
                if (key.Equals("model_provider", StringComparison.Ordinal))
                    provider = val;
                else if (key.Equals("model_catalog_json", StringComparison.Ordinal))
                    hasCatalog = true;
            }
            bool isOfficial = string.IsNullOrWhiteSpace(provider)
                || provider.Equals("openai", StringComparison.OrdinalIgnoreCase);
            return new CodexOfficialConfigStatus(true, isOfficial && !hasCatalog, provider, hasCatalog);
        }
        catch
        {
            return new CodexOfficialConfigStatus(true, true, null, false);
        }
    }

    /// <summary>将 ~/.codex/config.toml 清理为纯官方配置（自动先留带时间戳备份，保留 MCP/插件/信任目录/桌面偏好）。</summary>
    public bool EnsurePureOfficialConfig(out string? backupPath)
    {
        backupPath = null;
        if (!File.Exists(ConfigTomlPath)) return false;
        var status = InspectConfigStatus();
        if (status.IsPureOfficial) return false;

        string[] lines = File.ReadAllLines(ConfigTomlPath);
        backupPath = $"{ConfigTomlPath}.bak.{DateTime.Now:yyyyMMdd-HHmmss}";
        File.Copy(ConfigTomlPath, backupPath, overwrite: true);

        var output = new List<string>(lines.Length);
        bool inRoot = true;
        bool skippingTable = false;
        foreach (string raw in lines)
        {
            string trimmed = raw.Trim();
            if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
            {
                inRoot = false;
                string header = trimmed.Trim('[', ']').Trim();
                skippingTable = header.StartsWith("model_providers.custom", StringComparison.OrdinalIgnoreCase)
                    || header.StartsWith("model_providers.magpie", StringComparison.OrdinalIgnoreCase);
                if (skippingTable) continue;
                output.Add(raw);
                continue;
            }
            if (skippingTable) continue;

            if (inRoot && trimmed.Length > 0 && trimmed[0] != '#')
            {
                int eq = trimmed.IndexOf('=');
                if (eq > 0)
                {
                    string key = trimmed[..eq].Trim();
                    if (key.Equals("model_provider", StringComparison.Ordinal)
                        || key.Equals("model_catalog_json", StringComparison.Ordinal))
                    {
                        continue;
                    }
                    // 移除明显非官方的自定义路由/代理模型名
                    if (key.Equals("model", StringComparison.Ordinal))
                    {
                        string val = trimmed[(eq + 1)..].Trim().Trim('"', '\'');
                        if (val.Contains('/') || val.Contains("192-168", StringComparison.Ordinal) || val.Contains("terra", StringComparison.OrdinalIgnoreCase))
                            continue;
                    }
                }
            }
            output.Add(raw);
        }

        AtomicFile.WriteText(ConfigTomlPath, string.Join(Environment.NewLine, output) + Environment.NewLine);
        AppLog.Info($"[codex-sync] 已将本地 config.toml 清理为纯官方配置（备份：{backupPath}）");
        return true;
    }

    /// <summary>读取当前 ~/.codex/auth.json（不存在或格式异常时返回 null）。</summary>
    public CodexAuthDotJson? ReadCurrentAuth()
    {
        if (!File.Exists(AuthJsonPath)) return null;
        try
        {
            string raw = File.ReadAllText(AuthJsonPath);
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return JsonSerializer.Deserialize<CodexAuthDotJson>(raw, PrettyJson);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>将 AI-Tool 租约凭据原子写入 ~/.codex/auth.json，并记录切号时间线与按需刷新运行中的 Codex Desktop。</summary>
    public async Task<CodexSwitchResult> ApplyLeaseAsync(
        SyncCodexLeaseDto lease,
        AppConfig config,
        bool ensureOfficialConfig = true,
        bool restartRunningDesktopIfNeeded = true,
        CancellationToken ct = default)
    {
        if (lease is null || string.IsNullOrWhiteSpace(lease.AccessToken))
            return new CodexSwitchResult(false, "租约凭据缺少 access_token", false, false, null, null);

        // 文件清理、auth.json 原子写入与运行中进程枚举全部放到线程池执行，绝不阻塞 WPF UI 线程
        var (writeOk, writeError, cleaned, desktopState) = await Task.Run(() =>
        {
            Directory.CreateDirectory(_codexHome);

            bool didClean = false;
            if (ensureOfficialConfig)
                didClean = EnsurePureOfficialConfig(out _);

            string lastRefresh = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);
            var authDoc = new CodexAuthDotJson
            {
                AuthMode = "chatgpt",
                OpenAiApiKey = null,
                Tokens = new CodexAuthTokens
                {
                    IdToken = lease.IdToken ?? "",
                    AccessToken = lease.AccessToken,
                    RefreshToken = lease.RefreshToken ?? "",
                    AccountId = lease.AccountId,
                },
                LastRefresh = lastRefresh,
            };

            string json = JsonSerializer.Serialize(authDoc, PrettyJson);
            AtomicFile.WriteText(AuthJsonPath, json);

            // 回读校验，确保持久化内容完整无截断
            var verify = ReadCurrentAuth();
            if (verify?.Tokens is null || !string.Equals(verify.Tokens.AccessToken, lease.AccessToken, StringComparison.Ordinal))
                return (false, "写入 ~/.codex/auth.json 后回读校验失败", didClean, new CodexDesktopProcessState(false, false, null));

            RecordTimelineEntry(new CodexTimelineEntry
            {
                SwitchedAtUtc = DateTimeOffset.UtcNow,
                AiToolAccountId = lease.Id,
                LinkedSiteId = lease.LinkedSiteId,
                Email = lease.Email,
                WorkspaceAccountId = lease.AccountId,
                DisplayName = lease.DisplayName,
                LastKnownRefreshToken = lease.RefreshToken,
                LastKnownAccessToken = lease.AccessToken,
            });

            var state = _desktopController.Inspect();
            return (true, (string?)null, didClean, state);
        }, ct).ConfigureAwait(false);

        if (!writeOk)
            return new CodexSwitchResult(false, writeError ?? "写入 ~/.codex/auth.json 失败", cleaned, false, null, null);

        config.AiToolSync ??= new AiToolSyncConfig();
        config.AiToolSync.CurrentCodexAccountId = lease.Id;
        config.AiToolSync.CurrentCodexLinkedSiteId = lease.LinkedSiteId;
        config.AiToolSync.CurrentCodexEmail = lease.Email;
        config.AiToolSync.CurrentCodexWorkspaceId = lease.AccountId;

        // 严格遵守调用方 / 用户设置：restartRunningDesktopIfNeeded == false 时绝不终止或拉起 Codex Desktop。
        // 即使允许自动重启，也仅在 Codex Desktop 确实有可见窗口时才重新拉起；
        // 若 Codex 仅隐藏驻留在系统托盘（主窗口已关闭），只静默清理后台旧会话而不主动弹窗把 Codex 拉到前台。
        bool relaunched = false;
        bool stoppedHiddenTray = false;
        if (restartRunningDesktopIfNeeded && desktopState.IsRunning)
        {
            if (desktopState.HasVisibleWindow)
            {
                await Task.Delay(600, ct).ConfigureAwait(false);
                relaunched = await _desktopController.RestartAsync(desktopState.ExePath, config, ct).ConfigureAwait(false);
            }
            else
            {
                stoppedHiddenTray = await _desktopController.StopBackgroundOnlyAsync(ct).ConfigureAwait(false);
            }
        }

        string label = string.IsNullOrWhiteSpace(lease.Email) ? lease.DisplayName : lease.Email!;
        string msg = relaunched
            ? $"已切换 Codex 账号至 {label}（并已重启 Codex Desktop 生效）"
            : stoppedHiddenTray
                ? $"已切换 Codex 账号至 {label}（已关闭后台托盘旧会话，未主动弹窗）"
                : $"已切换 Codex 账号至 {label}（已写入 ~/.codex/auth.json）";
        if (cleaned)
        {
            msg += (!restartRunningDesktopIfNeeded && desktopState.IsRunning)
                ? " · 已同步还原为纯官方配置（请手动重启 Codex Desktop 生效）"
                : " · 已同步还原为纯官方配置";
        }

        AppLog.Info($"[codex-sync] {msg} (accountId={lease.Id}, workspace={lease.AccountId})");
        return new CodexSwitchResult(true, msg, cleaned, relaunched, lease.Email, lease.AccountId);
    }

    /// <summary>记录切号时间线条目（按时间升序持久化，用于日志精准归属）。</summary>
    public void RecordTimelineEntry(CodexTimelineEntry entry)
    {
        lock (_timelineGate)
        {
            _timeline.Add(entry);
            _timeline = _timeline.OrderBy(e => e.SwitchedAtUtc).ToList();
            // 保留最近 500 条切换记录足够覆盖数月日志归属
            if (_timeline.Count > 500)
                _timeline.RemoveRange(0, _timeline.Count - 500);
            SaveTimelineLocked();
        }
    }

    /// <summary>更新最新一条匹配账号的已知令牌快照（用于避免重复回推同一轮换）。</summary>
    public void UpdateLastKnownTokens(string aiToolAccountId, string accessToken, string refreshToken)
    {
        lock (_timelineGate)
        {
            for (int i = _timeline.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_timeline[i].AiToolAccountId, aiToolAccountId, StringComparison.OrdinalIgnoreCase))
                {
                    _timeline[i].LastKnownAccessToken = accessToken;
                    _timeline[i].LastKnownRefreshToken = refreshToken;
                    SaveTimelineLocked();
                    return;
                }
            }
        }
    }

    /// <summary>获取最新一次切号记录（当前激活账号）。</summary>
    public CodexTimelineEntry? GetLatestTimelineEntry()
    {
        lock (_timelineGate)
        {
            return _timeline.Count > 0 ? _timeline[^1] : null;
        }
    }

    /// <summary>按事件发生时刻在时间线中定位当时激活的 AI-Tool Codex 账号（若给定 workspaceAccountId 优先匹配）。</summary>
    public CodexTimelineEntry? ResolveAccountAt(DateTimeOffset eventUtc, string? workspaceAccountId = null)
    {
        lock (_timelineGate)
        {
            if (_timeline.Count == 0) return null;

            // 1. 找到 <= eventUtc 最近一次切换
            CodexTimelineEntry? best = null;
            for (int i = _timeline.Count - 1; i >= 0; i--)
            {
                if (_timeline[i].SwitchedAtUtc <= eventUtc.AddSeconds(5))
                {
                    best = _timeline[i];
                    break;
                }
            }

            if (best is not null && (string.IsNullOrWhiteSpace(workspaceAccountId)
                || string.Equals(best.WorkspaceAccountId, workspaceAccountId, StringComparison.OrdinalIgnoreCase)))
            {
                return best;
            }

            // 2. 若提供了 workspaceAccountId，兜底匹配同一 workspace 最近一条
            if (!string.IsNullOrWhiteSpace(workspaceAccountId))
            {
                for (int i = _timeline.Count - 1; i >= 0; i--)
                {
                    if (string.Equals(_timeline[i].WorkspaceAccountId, workspaceAccountId, StringComparison.OrdinalIgnoreCase))
                        return _timeline[i];
                }
            }

            return best;
        }
    }

    private void LoadTimeline()
    {
        lock (_timelineGate)
        {
            _timeline.Clear();
            if (!File.Exists(_timelinePath)) return;
            try
            {
                var loaded = JsonSerializer.Deserialize<List<CodexTimelineEntry>>(File.ReadAllText(_timelinePath), TimelineJson);
                if (loaded is { Count: > 0 })
                    _timeline.AddRange(loaded.OrderBy(e => e.SwitchedAtUtc));
            }
            catch
            {
                // 静默忽略损坏文件
            }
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
            AppLog.Warn($"[codex-sync] 保存 Codex 时间线失败：{ex.Message}");
        }
    }

    public sealed class WindowsCodexDesktopController : ICodexDesktopController
    {
        public static readonly WindowsCodexDesktopController Instance = new();

        /// <summary>
        /// 可选回调：返回当前运行中且允许强接管的本地监控桥端口（如 27890）。
        /// 切号后自动重启 Codex Desktop 时，优先通过 MSIX AppExecutionAlias 注入代理参数与环境变量，
        /// 防止重启后的客户端退回 Windows 系统代理（如 127.0.0.1:10808）。
        /// </summary>
        public static Func<int?>? HijackRelayPortProvider { get; set; }

        private const string ChromiumBypassList = "localhost;127.0.0.1;[::1];<local>;10.0.0.0/8;172.16.0.0/12;192.168.0.0/16";
        private const string EnvNoProxy = "localhost,127.0.0.1,::1,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,*.local";

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        private const uint GwOwner = 4;
        private const int GwlExStyle = -20;
        private const int WsExToolWindow = 0x00000080;

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        public CodexDesktopProcessState Inspect()
        {
            string? exePath = null;
            var desktopPids = new HashSet<uint>();
            try
            {
                foreach (var p in Process.GetProcesses())
                {
                    using (p)
                    {
                        string? path = null;
                        try { path = p.MainModule?.FileName; } catch { continue; }
                        if (!IsCodexDesktopExecutablePath(path)) continue;
                        exePath ??= path;
                        desktopPids.Add((uint)p.Id);
                    }
                }
            }
            catch { /* ignore */ }

            if (desktopPids.Count == 0)
                return new CodexDesktopProcessState(false, false, null);

            bool hasVisibleWindow = OperatingSystem.IsWindows() && HasAnyVisibleTopLevelWindow(desktopPids);
            return new CodexDesktopProcessState(true, hasVisibleWindow, exePath);
        }

        public async Task<bool> StopBackgroundOnlyAsync(CancellationToken ct)
        {
            int killed = await Task.Run(KillCodexDesktopProcesses, ct).ConfigureAwait(false);
            if (killed > 0)
            {
                await Task.Delay(300, ct).ConfigureAwait(false);
                AppLog.Info($"[codex-sync] 已静默结束 {killed} 个后台托盘 Codex Desktop 进程（未主动弹窗）");
                return true;
            }
            return false;
        }

        public async Task<bool> RestartAsync(string? runningExe, AppConfig config, CancellationToken ct)
        {
            try
            {
                await Task.Run(KillCodexDesktopProcesses, ct).ConfigureAwait(false);
                await Task.Delay(800, ct).ConfigureAwait(false);

                return await Task.Run(() =>
                {
                    string? launchTarget = runningExe;
                    if (string.IsNullOrWhiteSpace(launchTarget) || !File.Exists(launchTarget))
                    {
                        var disc = ClientDiscoveryService.Discover(config);
                        launchTarget = disc.EffectiveCodexDesktop.PrimaryPath;
                    }
                    if (string.IsNullOrWhiteSpace(launchTarget)) return false;

                    string? aumid = ClientDiscoveryService.TryResolveMsixAppUserModelId(launchTarget);
                    int? hijackPort = HijackRelayPortProvider?.Invoke();
                    string proxyArgs = hijackPort is int hp && hp > 0
                        ? $"--proxy-server=\"http://127.0.0.1:{hp}\" --proxy-bypass-list=\"{ChromiumBypassList}\""
                        : "";

                    if (!string.IsNullOrWhiteSpace(aumid))
                    {
                        // 优先经 MSIX AppExecutionAlias（如 chatgpt-desktop.exe）直接 CreateProcess 以注入代理环境变量与命令行参数
                        if (hijackPort is int port && port > 0)
                        {
                            string? execAlias = ClientDiscoveryService.TryResolveMsixAppExecutionAlias(launchTarget);
                            if (!string.IsNullOrWhiteSpace(execAlias))
                            {
                                try
                                {
                                    StartWithInjectedProxy(execAlias, proxyArgs, port);
                                    AppLog.Info($"[codex-sync] 已通过 AppExecutionAlias 重启并强接管 Codex Desktop（监控桥 127.0.0.1:{port}）");
                                    return true;
                                }
                                catch (Exception ex)
                                {
                                    AppLog.Warn($"[codex-sync] AppExecutionAlias 强接管启动受限（{ex.Message}），回退 AppsFolder 通道");
                                }
                            }
                        }

                        Process.Start(new ProcessStartInfo
                        {
                            FileName = "explorer.exe",
                            Arguments = $"shell:AppsFolder\\{aumid}",
                            UseShellExecute = true,
                        });
                        return true;
                    }

                    if (File.Exists(launchTarget))
                    {
                        if (hijackPort is int port && port > 0)
                        {
                            try
                            {
                                StartWithInjectedProxy(launchTarget, proxyArgs, port);
                                return true;
                            }
                            catch { /* fall through to ShellExecute */ }
                        }

                        Process.Start(new ProcessStartInfo
                        {
                            FileName = launchTarget,
                            UseShellExecute = true,
                        });
                        return true;
                    }
                    return false;
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[codex-sync] 重启 Codex Desktop 失败：{ex.Message}");
            }
            return false;
        }

        private static void StartWithInjectedProxy(string executablePath, string arguments, int port)
        {
            var psi = new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = arguments,
                WorkingDirectory = Path.GetDirectoryName(executablePath) ?? "",
                UseShellExecute = false,
            };
            string httpUrl = $"http://127.0.0.1:{port}";
            string socksUrl = $"socks5://127.0.0.1:{port}";
            psi.Environment["HTTP_PROXY"] = httpUrl;
            psi.Environment["HTTPS_PROXY"] = httpUrl;
            psi.Environment["ALL_PROXY"] = socksUrl;
            psi.Environment["http_proxy"] = httpUrl;
            psi.Environment["https_proxy"] = httpUrl;
            psi.Environment["all_proxy"] = socksUrl;
            psi.Environment["NO_PROXY"] = EnvNoProxy;
            psi.Environment["no_proxy"] = EnvNoProxy;
            Process.Start(psi);
        }

        private static bool IsCodexDesktopExecutablePath(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            string fileName = Path.GetFileName(path);
            return path.Contains("OpenAI.Codex", StringComparison.OrdinalIgnoreCase)
                && (fileName.Equals("ChatGPT.exe", StringComparison.OrdinalIgnoreCase)
                    || fileName.Equals("Codex.exe", StringComparison.OrdinalIgnoreCase));
        }

        private static bool HasAnyVisibleTopLevelWindow(HashSet<uint> targetPids)
        {
            bool found = false;
            try
            {
                EnumWindows((hWnd, _) =>
                {
                    GetWindowThreadProcessId(hWnd, out uint pid);
                    if (!targetPids.Contains(pid)) return true;
                    if (!IsWindowVisible(hWnd)) return true;
                    if (GetWindow(hWnd, GwOwner) != IntPtr.Zero) return true;
                    if ((GetWindowLong(hWnd, GwlExStyle) & WsExToolWindow) != 0) return true;
                    if (GetWindowTextLength(hWnd) <= 0) return true;
                    found = true;
                    return false;
                }, IntPtr.Zero);
            }
            catch { /* ignore */ }
            return found;
        }

        internal static int KillCodexDesktopProcesses()
        {
            int killed = 0;
            try
            {
                foreach (var p in Process.GetProcesses())
                {
                    using (p)
                    {
                        string? path = null;
                        try { path = p.MainModule?.FileName; } catch { continue; }
                        if (string.IsNullOrEmpty(path)) continue;
                        bool isCodexDesktop = IsCodexDesktopExecutablePath(path);
                        bool isCodexAppServer = path.Contains(@"\OpenAI\Codex\bin\", StringComparison.OrdinalIgnoreCase)
                            && Path.GetFileName(path).Equals("codex.exe", StringComparison.OrdinalIgnoreCase);
                        if (isCodexDesktop || isCodexAppServer)
                        {
                            try
                            {
                                p.Kill(entireProcessTree: true);
                                killed++;
                            }
                            catch { /* ignore */ }
                        }
                    }
                }
            }
            catch { /* ignore */ }
            return killed;
        }
    }
}
