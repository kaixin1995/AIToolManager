using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Core.Common.Config;
using Core.Common.Discovery;
using Core.Common.Logging;
using Microsoft.Win32;

namespace Core.Common.Tools;

/// <summary>
/// 统一 AI 工具安装、本地版本探测、官方新版检测与一键升级服务。
/// 全部 HTTP 检查与安装命令均自动复用本软件运行中的代理出口。
/// </summary>
public sealed class AiToolUpdateService : IDisposable
{
    private const string EnvNoProxyList = "localhost,127.0.0.1,::1,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,*.local";
    private const string AntigravityReleasesUrl = "https://antigravity.google/api/releases.json";
    private const string AntigravityGettingStartedUrl = "https://antigravity.google/docs/getting-started.md";
    private const string SelfLatestReleaseApiUrl = "https://api.github.com/repos/kaixin1995/AIToolManager/releases/latest";
    private const string CodexLatestReleaseApiUrl = "https://api.github.com/repos/openai/codex/releases/latest";
    private const string CodexInstallPs1Url = "https://chatgpt.com/codex/install.ps1";
    private const string ClaudeInstallPs1Url = "https://claude.ai/install.ps1";
    private const string OpenCodeLatestReleaseApiUrl = "https://api.github.com/repos/anomalyco/opencode/releases/latest";
    private const string DeepSeekDefaultFeedBaseUrl = "https://download.deepseek.com/dsh-desk/feeds/win-x64/";
    private const string DeepSeekReleasesApiUrl = "https://api.github.com/repos/deepseek-ai/deepseek-harness/releases?per_page=5";
    private const int WingetNoApplicableUpdateExitCode = -1978335189; // 0x8A15002B

    private readonly Func<AppConfig> _configProvider;
    private readonly Action _persistConfig;
    private readonly Func<HttpClient> _httpClientFactory;
    private readonly Func<HttpClient> _downloadHttpClientFactory;
    private readonly Func<string?> _proxyUrlProvider;
    private readonly Func<string> _currentAppVersionProvider;
    private readonly IToolCommandRunner _runner;
    private readonly Action<string> _openUrlHandler;
    private readonly Action<string> _launchInstallerHandler;
    private readonly IReadOnlyList<AiToolDefinition> _catalog;
    private readonly Func<string, string?> _commandResolver;
    private readonly bool _useCustomCommandResolver;
    private readonly string _nativeBinInstallRoot;
    private readonly Action<string> _addToUserPathHandler;

    private readonly object _gate = new();
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private List<AiToolStatusSnapshot> _snapshots = new();
    private CancellationTokenSource? _bgCts;
    private Task? _bgTask;

    public event Action<IReadOnlyList<AiToolStatusSnapshot>>? SnapshotsChanged;

    public AiToolUpdateService(
        Func<AppConfig> configProvider,
        Action persistConfig,
        Func<HttpClient> httpClientFactory,
        Func<string?> proxyUrlProvider,
        Func<string> currentAppVersionProvider,
        IToolCommandRunner? runner = null,
        Action<string>? openUrlHandler = null,
        Action<string>? launchInstallerHandler = null,
        IReadOnlyList<AiToolDefinition>? catalog = null,
        Func<HttpClient>? downloadHttpClientFactory = null,
        Func<string, string?>? commandResolver = null,
        string? nativeBinInstallRoot = null,
        Action<string>? addToUserPathHandler = null)
    {
        _configProvider = configProvider;
        _persistConfig = persistConfig;
        _httpClientFactory = httpClientFactory;
        _downloadHttpClientFactory = downloadHttpClientFactory ?? httpClientFactory;
        _proxyUrlProvider = proxyUrlProvider;
        _currentAppVersionProvider = currentAppVersionProvider;
        _runner = runner ?? new ProcessToolCommandRunner();
        _openUrlHandler = openUrlHandler ?? DefaultOpenExternal;
        _launchInstallerHandler = launchInstallerHandler ?? DefaultOpenExternal;
        _catalog = catalog ?? AiToolCatalog.All;
        _useCustomCommandResolver = commandResolver is not null;
        _commandResolver = commandResolver ?? ResolveCommandInPath;
        _nativeBinInstallRoot = !string.IsNullOrWhiteSpace(nativeBinInstallRoot)
            ? nativeBinInstallRoot
            : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _addToUserPathHandler = addToUserPathHandler ?? EnsureDirectoryInUserPath;

        // 预先填充空快照以便界面首次渲染即可看到完整工具列表
        _snapshots = _catalog.Select(def => new AiToolStatusSnapshot(
            def.Id, def, false, null, null, null, null,
            def.ChangelogUrl, def.OfficialDownloadUrl, false, "待检测", null, DateTimeOffset.MinValue)).ToList();
    }

    public IReadOnlyList<AiToolStatusSnapshot> GetSnapshots()
    {
        lock (_gate) return _snapshots.ToList();
    }

    public int UpdateAvailableCount
    {
        get { lock (_gate) return _snapshots.Count(s => s.UpdateAvailable); }
    }

    public string BuildUpdateBannerSummary()
    {
        lock (_gate)
        {
            var updatable = _snapshots.Where(s => s.UpdateAvailable).ToList();
            if (updatable.Count == 0) return "";
            return string.Join(" · ", updatable.Select(s => $"{s.Definition.DisplayName} {s.LocalVersion} → {s.LatestVersion}"));
        }
    }

    public void StartBackgroundChecks()
    {
        if (_bgTask is not null) return;
        _bgCts = new CancellationTokenSource();
        _bgTask = Task.Run(() => RunBackgroundLoopAsync(_bgCts.Token));
    }

    public void Dispose()
    {
        var cts = Interlocked.Exchange(ref _bgCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            try { _bgTask?.Wait(TimeSpan.FromSeconds(2)); } catch { }
            cts.Dispose();
        }
        _bgTask = null;
        _checkGate.Dispose();
    }

    private async Task RunBackgroundLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
            await TryAutoCheckAsync(ct).ConfigureAwait(false);

            using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                await TryAutoCheckAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 正常退出
        }
    }

    private async Task TryAutoCheckAsync(CancellationToken ct)
    {
        var cfg = _configProvider();
        cfg.ToolUpdates ??= new ToolUpdatesConfig();
        cfg.ToolUpdates.EnsureNormalized();

        bool neverProbed;
        lock (_gate) neverProbed = _snapshots.All(s => s.CheckedAtUtc == DateTimeOffset.MinValue);

        bool withinCooldown = !string.IsNullOrWhiteSpace(cfg.ToolUpdates.LastCheckedUtc)
            && DateTimeOffset.TryParse(cfg.ToolUpdates.LastCheckedUtc, out var lastUtc)
            && (DateTimeOffset.UtcNow - lastUtc.ToUniversalTime()) < TimeSpan.FromHours(cfg.ToolUpdates.CheckIntervalHours);

        if (!cfg.ToolUpdates.AutoCheckEnabled || withinCooldown)
        {
            if (neverProbed)
            {
                try { await ProbeLocalOnlyAsync(forceRefreshDiscovery: false, ct).ConfigureAwait(false); }
                catch (Exception ex) { AppLog.Debug($"[tool-updates] 本地版本探测失败：{ex.Message}"); }
            }
            return;
        }

        try { await CheckAllAsync(forceRefreshDiscovery: false, ct).ConfigureAwait(false); }
        catch (Exception ex) { AppLog.Debug($"[tool-updates] 后台自动检查失败：{ex.Message}"); }
    }

    /// <summary>仅探测本地已安装状态与版本号（不发起远端 HTTP 请求），保留已有的远端最新版信息。</summary>
    public async Task<IReadOnlyList<AiToolStatusSnapshot>> ProbeLocalOnlyAsync(
        bool forceRefreshDiscovery = false,
        CancellationToken ct = default)
    {
        await _checkGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cfg = _configProvider();
            var discovery = await Task.Run(() => ClientDiscoveryService.Discover(cfg, forceRefreshDiscovery), ct).ConfigureAwait(false);
            var localTasks = _catalog.Select(def => ProbeLocalToolAsync(def, discovery, ct)).ToList();
            await Task.WhenAll(localTasks).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;

            List<AiToolStatusSnapshot> updated;
            lock (_gate)
            {
                var prevById = _snapshots.ToDictionary(s => s.Id, StringComparer.OrdinalIgnoreCase);
                updated = new List<AiToolStatusSnapshot>(_catalog.Count);
                foreach (var localTask in localTasks)
                {
                    var local = localTask.Result;
                    var def = local.Definition;
                    prevById.TryGetValue(def.Id, out var prev);
                    string? latestVer = prev?.LatestVersion;
                    bool updateAvailable = local.IsInstalled && AiToolVersionParser.IsUpdateAvailable(local.LocalVersion, latestVer);
                    updated.Add(new AiToolStatusSnapshot(
                        def.Id, def, local.IsInstalled, local.InstalledPath, local.LocalVersion,
                        latestVer, prev?.LatestReleaseDate,
                        prev?.ReleaseUrl ?? def.ChangelogUrl,
                        prev?.DownloadUrl ?? def.OfficialDownloadUrl,
                        updateAvailable, local.InstallSource, prev?.CheckError, now));
                }
                _snapshots = updated;
            }

            NotifyChanged();
            return updated.ToList();
        }
        finally
        {
            _checkGate.Release();
        }
    }

    public async Task<IReadOnlyList<AiToolStatusSnapshot>> CheckAllAsync(
        bool forceRefreshDiscovery = false,
        CancellationToken ct = default)
    {
        await _checkGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var cfg = _configProvider();
            var discovery = await Task.Run(() => ClientDiscoveryService.Discover(cfg, forceRefreshDiscovery), ct).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;

            var localTasks = _catalog.Select(def => ProbeLocalToolAsync(def, discovery, ct)).ToList();
            await Task.WhenAll(localTasks).ConfigureAwait(false);

            bool hasDeepSeekDesktop = _catalog.Any(d => d.InstallMethod == AiToolInstallMethod.DeepSeekHarnessDesktopDownloader);
            string? deepSeekInstalledPath = hasDeepSeekDesktop
                ? localTasks.FirstOrDefault(t => t.Result.Definition.InstallMethod == AiToolInstallMethod.DeepSeekHarnessDesktopDownloader)?.Result.InstalledPath
                : null;

            // 并行探测远端最新版（每源独立超时与容错）
            var agTask = FetchAntigravityReleasesAsync(ct);
            var selfTask = FetchSelfLatestReleaseAsync(ct);
            var deepSeekTask = hasDeepSeekDesktop
                ? FetchDeepSeekHarnessReleaseAsync(deepSeekInstalledPath, ct)
                : Task.FromResult<(string? Version, string? Date, string? Url, string? DownloadUrl, string? Error)>((null, null, null, null, null));
            var npmTasks = _catalog
                .Where(d => !string.IsNullOrWhiteSpace(d.NpmPackageName))
                .Select(d => d.NpmPackageName!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(pkg => pkg, pkg => FetchNpmLatestVersionAsync(pkg, ct), StringComparer.OrdinalIgnoreCase);

            await Task.WhenAll(agTask, selfTask, deepSeekTask).ConfigureAwait(false);
            await Task.WhenAll(npmTasks.Values).ConfigureAwait(false);

            var (agLatestMap, agError) = agTask.Result;
            var (selfLatest, selfDate, selfUrl, selfError) = selfTask.Result;
            var (dsLatest, dsDate, dsUrl, dsDownloadUrl, dsError) = deepSeekTask.Result;

            var next = new List<AiToolStatusSnapshot>(_catalog.Count);
            foreach (var localTask in localTasks)
            {
                var local = localTask.Result;
                var def = local.Definition;

                string? latestVer = null;
                string? latestDate = null;
                string? releaseUrl = def.ChangelogUrl;
                string? downloadUrl = def.OfficialDownloadUrl;
                string? checkErr = null;

                if (!string.IsNullOrWhiteSpace(def.AntigravityReleaseKey))
                {
                    if (agLatestMap.TryGetValue(def.AntigravityReleaseKey, out var info))
                    {
                        latestVer = info.Version;
                        latestDate = info.Date;
                        if (!string.IsNullOrWhiteSpace(info.Url))
                            releaseUrl = info.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                                ? info.Url
                                : $"https://antigravity.google{info.Url}";
                    }
                    else
                    {
                        checkErr = agError;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(def.NpmPackageName) && npmTasks.TryGetValue(def.NpmPackageName, out var npmT))
                {
                    var (ver, err) = npmT.Result;
                    latestVer = ver;
                    checkErr = err;
                }
                else if (def.InstallMethod == AiToolInstallMethod.DeepSeekHarnessDesktopDownloader)
                {
                    latestVer = dsLatest;
                    latestDate = dsDate;
                    if (!string.IsNullOrWhiteSpace(dsUrl)) releaseUrl = dsUrl;
                    if (!string.IsNullOrWhiteSpace(dsDownloadUrl)) downloadUrl = dsDownloadUrl;
                    checkErr = dsError;
                }
                else if (def.InstallMethod == AiToolInstallMethod.GitHubSelfRelease)
                {
                    latestVer = selfLatest;
                    latestDate = selfDate;
                    if (!string.IsNullOrWhiteSpace(selfUrl))
                    {
                        releaseUrl = selfUrl;
                        downloadUrl = selfUrl;
                    }
                    checkErr = selfError;
                }

                bool updateAvailable = local.IsInstalled && AiToolVersionParser.IsUpdateAvailable(local.LocalVersion, latestVer);
                next.Add(new AiToolStatusSnapshot(
                    def.Id, def, local.IsInstalled, local.InstalledPath, local.LocalVersion,
                    latestVer, latestDate, releaseUrl, downloadUrl,
                    updateAvailable, local.InstallSource, checkErr, now));
            }

            lock (_gate) _snapshots = next;

            cfg.ToolUpdates ??= new ToolUpdatesConfig();
            cfg.ToolUpdates.LastCheckedUtc = now.ToString("O");
            try { _persistConfig(); } catch { }

            NotifyChanged();
            return next;
        }
        finally
        {
            _checkGate.Release();
        }
    }

    public async Task<AiToolActionResult> InstallOrUpgradeAsync(
        string toolId,
        Action<string>? onOutputLine = null,
        CancellationToken ct = default)
    {
        var def = _catalog.FirstOrDefault(d => string.Equals(d.Id, toolId, StringComparison.OrdinalIgnoreCase));
        if (def is null)
            return new AiToolActionResult(false, "未知工具标识", "");

        var current = GetSnapshots().FirstOrDefault(s => string.Equals(s.Id, toolId, StringComparison.OrdinalIgnoreCase));
        var logBuf = new StringBuilder();
        void Emit(string line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            lock (logBuf) logBuf.AppendLine(line);
            onOutputLine?.Invoke(line);
        }

        string? proxyUrl = _proxyUrlProvider();
        var env = BuildProxyEnvironment(proxyUrl);
        if (!string.IsNullOrWhiteSpace(proxyUrl))
            Emit($"[proxy] 已注入出站代理：{proxyUrl}");

        AiToolActionResult result;
        try
        {
            result = def.InstallMethod switch
            {
                AiToolInstallMethod.AgyCliInstallerOrUpdater =>
                    await InstallOrUpgradeAgyAsync(current, env, Emit, logBuf, ct).ConfigureAwait(false),
                AiToolInstallMethod.CodexCliInstaller =>
                    await InstallOrUpgradeCodexCliAsync(def, current, env, Emit, logBuf, ct).ConfigureAwait(false),
                AiToolInstallMethod.ClaudeCodeInstaller =>
                    await InstallOrUpgradeClaudeCodeAsync(def, current, env, Emit, logBuf, ct).ConfigureAwait(false),
                AiToolInstallMethod.OpenCodeCliInstaller =>
                    await InstallOrUpgradeOpenCodeCliAsync(def, current, env, Emit, logBuf, ct).ConfigureAwait(false),
                AiToolInstallMethod.DeepSeekHarnessDesktopDownloader =>
                    await DownloadAndLaunchDeepSeekHarnessDesktopAsync(def, current, Emit, logBuf, ct).ConfigureAwait(false),
                AiToolInstallMethod.NpmGlobalOrWinget =>
                    await InstallOrUpgradeNpmOrWingetAsync(def, current, env, Emit, logBuf, ct).ConfigureAwait(false),
                AiToolInstallMethod.AntigravityDesktopDownloader =>
                    await DownloadAndLaunchAntigravityDesktopAsync(def, current, Emit, logBuf, ct).ConfigureAwait(false),
                AiToolInstallMethod.MsixStoreOrOfficial =>
                    OpenExternalAction(def.OfficialDownloadUrl, "已打开 Codex Desktop 官方页面（MSIX 桌面端请通过 Microsoft Store 或官方包升级）", Emit, logBuf),
                AiToolInstallMethod.GitHubSelfRelease =>
                    OpenExternalAction(current?.ReleaseUrl ?? def.OfficialDownloadUrl, "已打开 AIToolManager 最新版本发布页", Emit, logBuf),
                _ => new AiToolActionResult(false, "不支持的安装方式", ""),
            };
        }
        catch (OperationCanceledException)
        {
            Emit("[cancelled] 操作已取消");
            return new AiToolActionResult(false, $"{def.DisplayName} 操作已取消", logBuf.ToString().Trim());
        }
        catch (Exception ex)
        {
            Emit($"[error] {ex.Message}");
            return new AiToolActionResult(false, $"{def.DisplayName} 操作失败：{ex.Message}", logBuf.ToString().Trim());
        }

        if (result.Success && !result.OpenedExternalPage)
        {
            ClientDiscoveryService.InvalidateCache();
            await RefreshSingleSnapshotAsync(def, ct).ConfigureAwait(false);
        }
        return result;
    }

    private async Task<AiToolActionResult> InstallOrUpgradeAgyAsync(
        AiToolStatusSnapshot? current,
        Dictionary<string, string> env,
        Action<string> emit,
        StringBuilder logBuf,
        CancellationToken ct)
    {
        if (current?.IsInstalled == true && !string.IsNullOrWhiteSpace(current.InstalledPath))
        {
            emit($"[run] \"{current.InstalledPath}\" update");
            var output = await _runner.RunAsync(
                new ToolCommandRequest(
                    current.InstalledPath,
                    new[] { "update" },
                    null,
                    env,
                    TimeoutSeconds: 300,
                    EnvKeysToRemove: new[] { "AGY_CLI_DISABLE_AUTO_UPDATE" }),
                emit, ct).ConfigureAwait(false);

            bool ok = !output.TimedOut && output.ExitCode == 0;
            return new AiToolActionResult(
                ok,
                ok ? "Antigravity CLI (agy) 升级完成" : (output.TimedOut ? "agy 升级超时" : $"agy 升级失败（退出码 {output.ExitCode}）"),
                logBuf.ToString().Trim());
        }

        // 优先经由本服务 HTTP 客户端拉取安装脚本（兼容 SOCKS5/HTTP 上游代理），失败再回退 PowerShell irm
        string? scriptPath = null;
        try
        {
            emit("[fetch] 正在下载官方 agy 安装脚本…");
            using var fetchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            fetchCts.CancelAfter(TimeSpan.FromSeconds(25));
            string script = await _httpClientFactory().GetStringAsync("https://antigravity.google/cli/install.ps1", fetchCts.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(script))
            {
                string dlDir = Path.Combine(Path.GetTempPath(), "AIToolManager-Downloads");
                Directory.CreateDirectory(dlDir);
                scriptPath = Path.Combine(dlDir, "install-agy.ps1");
                await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            emit($"[warn] 预下载安装脚本失败，回退 PowerShell irm：{ex.Message}");
        }

        ToolCommandOutput installOut;
        if (!string.IsNullOrWhiteSpace(scriptPath))
        {
            emit($"[run] powershell -File \"{scriptPath}\"");
            installOut = await _runner.RunAsync(
                new ToolCommandRequest(
                    "powershell.exe",
                    new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath },
                    null, env, TimeoutSeconds: 300),
                emit, ct).ConfigureAwait(false);
            try { File.Delete(scriptPath); } catch { }
        }
        else
        {
            emit("[run] 执行官方 PowerShell 安装脚本：irm https://antigravity.google/cli/install.ps1 | iex");
            installOut = await _runner.RunAsync(
                new ToolCommandRequest(
                    "powershell.exe",
                    new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", "irm https://antigravity.google/cli/install.ps1 | iex" },
                    null, env, TimeoutSeconds: 300),
                emit, ct).ConfigureAwait(false);
        }

        bool installOk = !installOut.TimedOut && installOut.ExitCode == 0;
        return new AiToolActionResult(
            installOk,
            installOk ? "Antigravity CLI (agy) 安装完成" : (installOut.TimedOut ? "agy 安装超时" : $"agy 安装失败（退出码 {installOut.ExitCode}）"),
            logBuf.ToString().Trim());
    }

    private async Task<AiToolActionResult> InstallOrUpgradeCodexCliAsync(
        AiToolDefinition def,
        AiToolStatusSnapshot? current,
        Dictionary<string, string> env,
        Action<string> emit,
        StringBuilder logBuf,
        CancellationToken ct)
    {
        string? npmPath = ResolveNpmCommandPath();
        if (!string.IsNullOrWhiteSpace(npmPath) && current?.InstallSource != "GitHub 原生")
        {
            return await RunNpmInstallGlobalAsync(def, current, npmPath!, env, emit, logBuf, ct).ConfigureAwait(false);
        }

        // 未检测到 npm（或当前已是 GitHub 原生单文件）：严禁误调 winget OpenAI.Codex（会与 MSIX Codex Desktop 冲突报错 -1978335189）
        emit("[info] 未检测到可用 npm，改为下载 OpenAI Codex 官方 Windows 原生二进制（避免与商店版 Codex Desktop 包 ID 冲突）");
        string archToken = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "aarch64" : "x86_64";
        string preferredZip = $"codex-{archToken}-pc-windows-msvc.exe.zip";
        string preferredExe = $"codex-{archToken}-pc-windows-msvc.exe";
        string preferredTarGz = $"codex-{archToken}-pc-windows-msvc.exe.tar.gz";

        var nativeRes = await TryInstallGitHubNativeBinaryAsync(
            def,
            CodexLatestReleaseApiUrl,
            commandFileName: "codex.exe",
            installSubFolder: "codex",
            assetNameCandidates: new[] { preferredZip, preferredExe, preferredTarGz },
            emit, logBuf, ct).ConfigureAwait(false);
        if (nativeRes is not null)
            return nativeRes;

        emit("[warn] GitHub 原生包下载失败，回退尝试 OpenAI 官方 PowerShell 安装脚本…");
        return await RunPreDownloadedPowerShellScriptAsync(
            def,
            CodexInstallPs1Url,
            "install-codex.ps1",
            env, emit, logBuf, ct).ConfigureAwait(false);
    }

    private async Task<AiToolActionResult> InstallOrUpgradeClaudeCodeAsync(
        AiToolDefinition def,
        AiToolStatusSnapshot? current,
        Dictionary<string, string> env,
        Action<string> emit,
        StringBuilder logBuf,
        CancellationToken ct)
    {
        string? npmPath = ResolveNpmCommandPath();
        if (!string.IsNullOrWhiteSpace(npmPath) && current?.InstallSource != "官方原生")
        {
            return await RunNpmInstallGlobalAsync(def, current, npmPath!, env, emit, logBuf, ct).ConfigureAwait(false);
        }

        emit("[info] 未检测到可用 npm（或当前为官方原生安装），使用 Anthropic 官方 PowerShell 安装脚本…");
        return await RunPreDownloadedPowerShellScriptAsync(
            def,
            ClaudeInstallPs1Url,
            "install-claude.ps1",
            env, emit, logBuf, ct).ConfigureAwait(false);
    }

    private async Task<AiToolActionResult> InstallOrUpgradeOpenCodeCliAsync(
        AiToolDefinition def,
        AiToolStatusSnapshot? current,
        Dictionary<string, string> env,
        Action<string> emit,
        StringBuilder logBuf,
        CancellationToken ct)
    {
        string? npmPath = ResolveNpmCommandPath();
        if (!string.IsNullOrWhiteSpace(npmPath) && current?.InstallSource != "GitHub 原生")
        {
            return await RunNpmInstallGlobalAsync(def, current, npmPath!, env, emit, logBuf, ct).ConfigureAwait(false);
        }

        emit("[info] 未检测到可用 npm，改为下载 OpenCode 官方 GitHub Windows 原生二进制…");
        string archToken = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        var nativeRes = await TryInstallGitHubNativeBinaryAsync(
            def,
            OpenCodeLatestReleaseApiUrl,
            commandFileName: "opencode.exe",
            installSubFolder: "opencode",
            assetNameCandidates: new[] { $"opencode-windows-{archToken}.zip", $"opencode-windows-{archToken}-baseline.zip" },
            emit, logBuf, ct).ConfigureAwait(false);
        if (nativeRes is not null)
            return nativeRes;

        string? wingetPath = _commandResolver("winget.exe") ?? _commandResolver("winget");
        if (!string.IsNullOrWhiteSpace(def.WingetId) && !string.IsNullOrWhiteSpace(wingetPath))
        {
            return await RunWingetActionAsync(def, current, wingetPath!, env, emit, logBuf, ct).ConfigureAwait(false);
        }

        return new AiToolActionResult(false, $"{def.DisplayName} 原生包下载失败，且未检测到 npm / winget", logBuf.ToString().Trim());
    }

    private async Task<AiToolActionResult?> TryInstallGitHubNativeBinaryAsync(
        AiToolDefinition def,
        string releaseApiUrl,
        string commandFileName,
        string installSubFolder,
        string[] assetNameCandidates,
        Action<string> emit,
        StringBuilder logBuf,
        CancellationToken ct)
    {
        try
        {
            emit($"[fetch] 正在查询 {def.DisplayName} 最新 GitHub 发布资产…");
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(20));
            using var req = new HttpRequestMessage(HttpMethod.Get, releaseApiUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", "AIToolManager");
            using var resp = await _httpClientFactory().SendAsync(req, reqCts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                emit($"[warn] GitHub API 返回 HTTP {(int)resp.StatusCode}");
                return null;
            }

            string json = await resp.Content.ReadAsStringAsync(reqCts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                return null;

            string? pickedName = null;
            string? pickedUrl = null;
            foreach (var candidateName in assetNameCandidates)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    string? name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                    string? dl = asset.TryGetProperty("browser_download_url", out var u) ? u.GetString() : null;
                    if (string.Equals(name, candidateName, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(dl))
                    {
                        pickedName = name;
                        pickedUrl = dl;
                        break;
                    }
                }
                if (pickedUrl is not null) break;
            }

            if (string.IsNullOrWhiteSpace(pickedUrl) || string.IsNullOrWhiteSpace(pickedName))
            {
                emit($"[warn] 未在发布资产中找到匹配包：{string.Join(", ", assetNameCandidates)}");
                return null;
            }

            string dlDir = Path.Combine(Path.GetTempPath(), "AIToolManager-Downloads", $"{installSubFolder}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dlDir);
            string archivePath = Path.Combine(dlDir, pickedName);

            try
            {
                emit($"[download] {pickedUrl}");
                using var dlResp = await _downloadHttpClientFactory().GetAsync(pickedUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                dlResp.EnsureSuccessStatusCode();
                await DownloadStreamToFileAsync(dlResp, archivePath, emit, ct).ConfigureAwait(false);

                string targetDir = Path.Combine(_nativeBinInstallRoot, installSubFolder);
                Directory.CreateDirectory(targetDir);
                string targetExe = Path.Combine(targetDir, commandFileName);

                string? extractedExe = null;
                if (pickedName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    string extractDir = Path.Combine(dlDir, "extracted");
                    ZipFile.ExtractToDirectory(archivePath, extractDir, overwriteFiles: true);
                    extractedExe = Directory.EnumerateFiles(extractDir, "*.exe", SearchOption.AllDirectories)
                        .OrderByDescending(f => string.Equals(Path.GetFileName(f), commandFileName, StringComparison.OrdinalIgnoreCase))
                        .FirstOrDefault();
                }
                else if (pickedName.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
                {
                    string extractDir = Path.Combine(dlDir, "extracted");
                    Directory.CreateDirectory(extractDir);
                    var tarOut = await _runner.RunAsync(
                        new ToolCommandRequest("tar.exe", new[] { "-xzf", archivePath, "-C", extractDir }, null, new Dictionary<string, string>(), 120),
                        emit, ct).ConfigureAwait(false);
                    if (!tarOut.TimedOut && tarOut.ExitCode == 0)
                    {
                        extractedExe = Directory.EnumerateFiles(extractDir, "*.exe", SearchOption.AllDirectories)
                            .OrderByDescending(f => string.Equals(Path.GetFileName(f), commandFileName, StringComparison.OrdinalIgnoreCase))
                            .FirstOrDefault();
                    }
                }
                else if (pickedName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    extractedExe = archivePath;
                }

                if (string.IsNullOrWhiteSpace(extractedExe) || !File.Exists(extractedExe))
                {
                    emit("[warn] 下载完成但未在安装包中找到 .exe 可执行文件");
                    return null;
                }

                if (File.Exists(targetExe))
                {
                    try { File.Delete(targetExe); }
                    catch
                    {
                        // 正在运行中的 exe 允许先改名让位
                        string oldBackup = targetExe + $".{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.old";
                        File.Move(targetExe, oldBackup, overwrite: true);
                    }
                }
                File.Copy(extractedExe, targetExe, overwrite: true);
                _addToUserPathHandler(targetDir);
                emit($"[install] 已安装原生程序：{targetExe}");
                emit($"[path] 已确保加入用户 PATH：{targetDir}（新开终端即可直接运行）");

                return new AiToolActionResult(
                    true,
                    $"{def.DisplayName} 已通过 GitHub 原生二进制安装/升级完成",
                    logBuf.ToString().Trim());
            }
            finally
            {
                try { Directory.Delete(dlDir, recursive: true); } catch { }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            emit($"[warn] GitHub 原生安装异常：{ex.Message}");
            return null;
        }
    }

    private async Task<AiToolActionResult> RunPreDownloadedPowerShellScriptAsync(
        AiToolDefinition def,
        string scriptUrl,
        string tempFileName,
        Dictionary<string, string> env,
        Action<string> emit,
        StringBuilder logBuf,
        CancellationToken ct)
    {
        string? scriptPath = null;
        try
        {
            emit($"[fetch] 正在下载官方安装脚本：{scriptUrl}");
            using var fetchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            fetchCts.CancelAfter(TimeSpan.FromSeconds(25));
            string script = await _httpClientFactory().GetStringAsync(scriptUrl, fetchCts.Token).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(script))
            {
                string dlDir = Path.Combine(Path.GetTempPath(), "AIToolManager-Downloads");
                Directory.CreateDirectory(dlDir);
                scriptPath = Path.Combine(dlDir, tempFileName);
                await File.WriteAllTextAsync(scriptPath, script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            emit($"[warn] 预下载安装脚本失败，回退 PowerShell irm：{ex.Message}");
        }

        ToolCommandOutput installOut;
        if (!string.IsNullOrWhiteSpace(scriptPath))
        {
            emit($"[run] powershell -File \"{scriptPath}\"");
            installOut = await _runner.RunAsync(
                new ToolCommandRequest(
                    "powershell.exe",
                    new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", scriptPath },
                    null, env, TimeoutSeconds: 300),
                emit, ct).ConfigureAwait(false);
            try { File.Delete(scriptPath); } catch { }
        }
        else
        {
            emit($"[run] irm {scriptUrl} | iex");
            installOut = await _runner.RunAsync(
                new ToolCommandRequest(
                    "powershell.exe",
                    new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", $"irm {scriptUrl} | iex" },
                    null, env, TimeoutSeconds: 300),
                emit, ct).ConfigureAwait(false);
        }

        bool ok = !installOut.TimedOut && installOut.ExitCode == 0;
        return new AiToolActionResult(
            ok,
            ok ? $"{def.DisplayName} 安装/升级完成"
               : (installOut.TimedOut ? $"{def.DisplayName} 安装超时" : $"{def.DisplayName} 安装失败（退出码 {installOut.ExitCode}）"),
            logBuf.ToString().Trim());
    }

    private async Task<AiToolActionResult> InstallOrUpgradeNpmOrWingetAsync(
        AiToolDefinition def,
        AiToolStatusSnapshot? current,
        Dictionary<string, string> env,
        Action<string> emit,
        StringBuilder logBuf,
        CancellationToken ct)
    {
        string? npmPath = ResolveNpmCommandPath();
        string? wingetPath = _commandResolver("winget.exe") ?? _commandResolver("winget");

        bool useWinget = !string.IsNullOrWhiteSpace(def.WingetId)
            && (current?.InstallSource == "winget" || string.IsNullOrWhiteSpace(npmPath))
            && !string.IsNullOrWhiteSpace(wingetPath);

        if (useWinget)
        {
            return await RunWingetActionAsync(def, current, wingetPath!, env, emit, logBuf, ct).ConfigureAwait(false);
        }

        if (string.IsNullOrWhiteSpace(npmPath) || string.IsNullOrWhiteSpace(def.NpmPackageName))
        {
            emit("[hint] 未检测到 Node.js / npm，请先安装 Node.js (https://nodejs.org) 后再一键安装");
            return new AiToolActionResult(false, "未检测到 npm（请先安装 Node.js：https://nodejs.org）", logBuf.ToString().Trim());
        }

        return await RunNpmInstallGlobalAsync(def, current, npmPath!, env, emit, logBuf, ct).ConfigureAwait(false);
    }

    private async Task<AiToolActionResult> RunNpmInstallGlobalAsync(
        AiToolDefinition def,
        AiToolStatusSnapshot? current,
        string npmPath,
        Dictionary<string, string> env,
        Action<string> emit,
        StringBuilder logBuf,
        CancellationToken ct)
    {
        string pkgSpec = $"{def.NpmPackageName}@latest";
        emit($"[run] npm install -g {pkgSpec}");
        var req = new ToolCommandRequest(
            "cmd.exe",
            new[] { "/d", "/c", npmPath, "install", "-g", pkgSpec },
            null, env, TimeoutSeconds: 600);
        var npmOut = await _runner.RunAsync(req, emit, ct).ConfigureAwait(false);
        bool npmOk = !npmOut.TimedOut && npmOut.ExitCode == 0;
        return new AiToolActionResult(
            npmOk,
            npmOk ? $"{def.DisplayName} 已通过 npm {(current?.IsInstalled == true ? "升级" : "安装")}完成"
                  : (npmOut.TimedOut ? $"{def.DisplayName} 安装超时" : $"{def.DisplayName} npm 操作失败（退出码 {npmOut.ExitCode}）"),
            logBuf.ToString().Trim());
    }

    private async Task<AiToolActionResult> RunWingetActionAsync(
        AiToolDefinition def,
        AiToolStatusSnapshot? current,
        string wingetPath,
        Dictionary<string, string> env,
        Action<string> emit,
        StringBuilder logBuf,
        CancellationToken ct)
    {
        string actionVerb = current?.IsInstalled == true ? "upgrade" : "install";
        emit($"[run] winget {actionVerb} --id {def.WingetId} --exact");
        var args = new[] { actionVerb, "--id", def.WingetId!, "--exact", "--accept-source-agreements", "--accept-package-agreements" };
        var output = await _runner.RunAsync(new ToolCommandRequest(wingetPath, args, null, env, 600), emit, ct).ConfigureAwait(false);
        bool ok = !output.TimedOut && output.ExitCode == 0;
        string errSummary = output.ExitCode == WingetNoApplicableUpdateExitCode
            ? $"{def.DisplayName} winget 报告未发现可安装/可升级的新版本（可能已最新或存在同 ID 软件包冲突）"
            : $"{def.DisplayName} winget 操作失败（退出码 {output.ExitCode}）";
        return new AiToolActionResult(
            ok,
            ok ? $"{def.DisplayName} 已通过 winget {(current?.IsInstalled == true ? "升级" : "安装")}完成" : errSummary,
            logBuf.ToString().Trim());
    }

    private async Task<AiToolActionResult> DownloadAndLaunchDeepSeekHarnessDesktopAsync(
        AiToolDefinition def,
        AiToolStatusSnapshot? current,
        Action<string> emit,
        StringBuilder logBuf,
        CancellationToken ct)
    {
        string? exeUrl = current?.DownloadUrl is { } curUrl && curUrl.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? curUrl
            : null;
        string? latestVer = current?.LatestVersion;

        if (string.IsNullOrWhiteSpace(exeUrl))
        {
            emit("[fetch] 正在获取 DeepSeek Harness 官方 Windows 安装包地址…");
            var (ver, _, _, dlUrl, err) = await FetchDeepSeekHarnessReleaseAsync(current?.InstalledPath, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(ver)) latestVer = ver;
            if (!string.IsNullOrWhiteSpace(dlUrl) && dlUrl.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                exeUrl = dlUrl;
            else if (!string.IsNullOrWhiteSpace(err))
                emit($"[warn] 获取安装包直链失败：{err}");
        }

        if (string.IsNullOrWhiteSpace(exeUrl))
            return OpenExternalAction(def.OfficialDownloadUrl, "未能解析安装包直链，已为你打开 DeepSeek Harness 官方发布页", emit, logBuf);

        string safeVer = AiToolVersionParser.ExtractVersion(latestVer) ?? "latest";
        string dlDir = Path.Combine(Path.GetTempPath(), "AIToolManager-Downloads");
        Directory.CreateDirectory(dlDir);
        string destPath = Path.Combine(dlDir, $"DeepSeek-Harness-Setup-{safeVer}.exe");

        emit($"[download] {exeUrl}");
        using var resp = await _downloadHttpClientFactory().GetAsync(exeUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await DownloadStreamToFileAsync(resp, destPath, emit, ct).ConfigureAwait(false);

        emit($"[launch] 正在启动官方安装向导：{destPath}");
        _launchInstallerHandler(destPath);
        return new AiToolActionResult(
            true,
            $"已下载并启动 DeepSeek Harness {safeVer} 安装程序",
            logBuf.ToString().Trim(),
            OpenedExternalPage: true);
    }

    private static async Task DownloadStreamToFileAsync(
        HttpResponseMessage resp,
        string destPath,
        Action<string> emit,
        CancellationToken ct)
    {
        long? total = resp.Content.Headers.ContentLength;
        await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        var buf = new byte[81920];
        long received = 0;
        int lastReportedPct = -1;
        int read;
        while ((read = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
            received += read;
            if (total is > 0)
            {
                int pct = (int)(received * 100L / total.Value);
                if (pct >= lastReportedPct + 20 || pct == 100)
                {
                    lastReportedPct = pct;
                    emit($"[download] 进度 {pct}% ({received / 1048576.0:0.0} / {total.Value / 1048576.0:0.0} MB)");
                }
            }
        }
    }

    private async Task<AiToolActionResult> DownloadAndLaunchAntigravityDesktopAsync(
        AiToolDefinition def,
        AiToolStatusSnapshot? current,
        Action<string> emit,
        StringBuilder logBuf,
        CancellationToken ct)
    {
        emit("[fetch] 正在获取 Antigravity Desktop 官方 Windows x64 安装包地址…");
        var client = _httpClientFactory();
        string? exeUrl = null;
        try
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            reqCts.CancelAfter(TimeSpan.FromSeconds(20));
            string md = await client.GetStringAsync(AntigravityGettingStartedUrl, reqCts.Token).ConfigureAwait(false);
            exeUrl = AiToolVersionParser.ExtractAntigravityDesktopWinX64Url(md);
        }
        catch (Exception ex)
        {
            emit($"[warn] 获取安装清单失败：{ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(exeUrl))
        {
            return OpenExternalAction(def.OfficialDownloadUrl, "未能解析直链，已为你打开官方下载页", emit, logBuf);
        }

        string safeVer = AiToolVersionParser.ExtractVersion(current?.LatestVersion) ?? "latest";
        string dlDir = Path.Combine(Path.GetTempPath(), "AIToolManager-Downloads");
        Directory.CreateDirectory(dlDir);
        string destPath = Path.Combine(dlDir, $"Antigravity-x64-{safeVer}.exe");

        emit($"[download] {exeUrl}");
        using var resp = await _downloadHttpClientFactory().GetAsync(exeUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        long? total = resp.Content.Headers.ContentLength;
        await using (var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
        await using (var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
        {
            var buf = new byte[81920];
            long received = 0;
            int lastReportedPct = -1;
            int read;
            while ((read = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
                received += read;
                if (total is > 0)
                {
                    int pct = (int)(received * 100L / total.Value);
                    if (pct >= lastReportedPct + 20 || pct == 100)
                    {
                        lastReportedPct = pct;
                        emit($"[download] 进度 {pct}% ({received / 1048576.0:0.0} / {total.Value / 1048576.0:0.0} MB)");
                    }
                }
            }
        }

        emit($"[launch] 正在启动官方安装向导：{destPath}");
        emit("[tip] 升级运行中的 Antigravity Desktop 前请先保存对话；升级后请确认增强插件状态。");
        _launchInstallerHandler(destPath);
        return new AiToolActionResult(
            true,
            $"已下载并启动 Antigravity Desktop {safeVer} 安装程序",
            logBuf.ToString().Trim(),
            OpenedExternalPage: true);
    }

    private AiToolActionResult OpenExternalAction(string url, string summary, Action<string> emit, StringBuilder logBuf)
    {
        emit($"[open] {url}");
        _openUrlHandler(url);
        return new AiToolActionResult(true, summary, logBuf.ToString().Trim(), OpenedExternalPage: true);
    }

    private sealed record LocalProbeResult(
        AiToolDefinition Definition,
        bool IsInstalled,
        string? InstalledPath,
        string? LocalVersion,
        string InstallSource);

    private async Task<LocalProbeResult> ProbeLocalToolAsync(
        AiToolDefinition def,
        ClientDiscoveryResult discovery,
        CancellationToken ct)
    {
        switch (def.Id)
        {
            case "antigravity-desktop":
            {
                var path = discovery.Desktop.IsFound ? discovery.Desktop.PrimaryPath : null;
                string? ver = null;
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    try
                    {
                        var fvi = FileVersionInfo.GetVersionInfo(path);
                        var prodVer = AiToolVersionParser.ExtractVersion(fvi.ProductVersion);
                        var fileVer = AiToolVersionParser.ExtractVersion(fvi.FileVersion);
                        ver = (fileVer is not null && prodVer is not null && AiToolVersionParser.Compare(fileVer, prodVer) == 0 && fileVer.Length < prodVer.Length)
                            ? fileVer
                            : (prodVer ?? fileVer);
                    }
                    catch { }
                }
                return new LocalProbeResult(def, !string.IsNullOrWhiteSpace(path), path, ver, path is null ? "未安装" : "官方桌面版");
            }
            case "agy-cli":
            {
                var path = discovery.Cli.IsFound ? discovery.Cli.PrimaryPath : null;
                if (string.IsNullOrWhiteSpace(path))
                {
                    var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                    var fallback = Path.Combine(localApp, "agy", "bin", "agy.exe");
                    if (File.Exists(fallback)) path = fallback;
                }
                string? ver = path is not null ? await RunVersionCommandAsync(path, isCmdScript: false, ct).ConfigureAwait(false) : null;
                return new LocalProbeResult(def, path is not null, path, ver, path is null ? "未安装" : "官方 CLI");
            }
            case "codex-desktop":
            {
                var path = discovery.EffectiveCodexDesktop.IsFound ? discovery.EffectiveCodexDesktop.PrimaryPath : null;
                string? ver = !string.IsNullOrWhiteSpace(path) ? TryReadMsixVersion(path) : null;
                if (ver is null && !string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    try { ver = AiToolVersionParser.ExtractVersion(FileVersionInfo.GetVersionInfo(path).ProductVersion); } catch { }
                }
                return new LocalProbeResult(def, path is not null, path, ver, path is null ? "未安装" : "MSIX / 官方");
            }
            case "deepseek-harness-desktop":
            {
                var (path, ver) = ProbeLocalDeepSeekHarnessDesktop();
                return new LocalProbeResult(def, path is not null, path, ver, path is null ? "未安装" : "官方桌面版");
            }
            case "aitoolmanager-self":
            {
                string ver = AiToolVersionParser.ExtractVersion(_currentAppVersionProvider()) ?? _currentAppVersionProvider();
                return new LocalProbeResult(def, true, Environment.ProcessPath, ver, "当前程序");
            }
            default:
            {
                string cmd = def.CliCommandName ?? def.Id;
                string? path = ResolveCliEntryPath(cmd);
                if (path is null && def.Id == "codex-cli" && discovery.EffectiveCodexCli.IsFound)
                    path = discovery.EffectiveCodexCli.PrimaryPath;

                bool isCmd = path is not null && (path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));
                string? ver = path is not null ? await RunVersionCommandAsync(path, isCmd, ct).ConfigureAwait(false) : null;
                string source = DetectCliInstallSource(path, cmd);
                return new LocalProbeResult(def, path is not null, path, ver, source);
            }
        }
    }

    private async Task<string?> RunVersionCommandAsync(string exePath, bool isCmdScript, CancellationToken ct)
    {
        try
        {
            var req = isCmdScript
                ? new ToolCommandRequest("cmd.exe", new[] { "/d", "/c", exePath, "--version" }, null, new Dictionary<string, string>(), 10)
                : new ToolCommandRequest(exePath, new[] { "--version" }, null, new Dictionary<string, string>(), 10);
            var output = await _runner.RunAsync(req, null, ct).ConfigureAwait(false);
            if (output.TimedOut) return null;
            return AiToolVersionParser.ExtractVersion(output.StdOut)
                   ?? AiToolVersionParser.ExtractVersion(output.StdErr);
        }
        catch
        {
            return null;
        }
    }

    private async Task RefreshSingleSnapshotAsync(AiToolDefinition def, CancellationToken ct)
    {
        var cfg = _configProvider();
        var discovery = await Task.Run(() => ClientDiscoveryService.Discover(cfg, forceRefresh: true), ct).ConfigureAwait(false);
        var local = await ProbeLocalToolAsync(def, discovery, ct).ConfigureAwait(false);

        lock (_gate)
        {
            int idx = _snapshots.FindIndex(s => string.Equals(s.Id, def.Id, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                var prev = _snapshots[idx];
                bool updateAvailable = local.IsInstalled && AiToolVersionParser.IsUpdateAvailable(local.LocalVersion, prev.LatestVersion);
                _snapshots[idx] = prev with
                {
                    IsInstalled = local.IsInstalled,
                    InstalledPath = local.InstalledPath,
                    LocalVersion = local.LocalVersion,
                    InstallSource = local.InstallSource,
                    UpdateAvailable = updateAvailable,
                    CheckedAtUtc = DateTimeOffset.UtcNow,
                };
            }
        }
        NotifyChanged();
    }

    private sealed record RemoteReleaseInfo(string? Version, string? Date, string? Url);

    private async Task<(Dictionary<string, RemoteReleaseInfo> Map, string? Error)> FetchAntigravityReleasesAsync(CancellationToken ct)
    {
        var map = new Dictionary<string, RemoteReleaseInfo>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            string json = await _httpClientFactory().GetStringAsync(AntigravityReleasesUrl, cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("latest", out var latest) && latest.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in latest.EnumerateObject())
                {
                    if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                    string? ver = prop.Value.TryGetProperty("version", out var v) ? v.GetString() : null;
                    string? date = prop.Value.TryGetProperty("date", out var d) ? d.GetString() : null;
                    string? url = prop.Value.TryGetProperty("url", out var u) ? u.GetString() : null;
                    map[prop.Name] = new RemoteReleaseInfo(ver, date, url);
                }
            }
            return (map, null);
        }
        catch (Exception ex)
        {
            return (map, ex.Message);
        }
    }

    private async Task<(string? Version, string? Error)> FetchNpmLatestVersionAsync(string packageName, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            string latestUrl = $"https://registry.npmjs.org/{packageName}/latest";
            using var resp = await _httpClientFactory().GetAsync(latestUrl, cts.Token).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                string? ver = doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
                return (ver, null);
            }

            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                string pkgUrl = $"https://registry.npmjs.org/{packageName}";
                using var pkgResp = await _httpClientFactory().GetAsync(pkgUrl, cts.Token).ConfigureAwait(false);
                if (!pkgResp.IsSuccessStatusCode)
                    return (null, $"HTTP {(int)pkgResp.StatusCode}");
                string json = await pkgResp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("dist-tags", out var tags) && tags.ValueKind == JsonValueKind.Object)
                {
                    foreach (var key in new[] { "latest", "rc", "next" })
                    {
                        if (tags.TryGetProperty(key, out var tv) && !string.IsNullOrWhiteSpace(tv.GetString()))
                            return (tv.GetString(), null);
                    }
                    foreach (var prop in tags.EnumerateObject())
                    {
                        if (!string.IsNullOrWhiteSpace(prop.Value.GetString()))
                            return (prop.Value.GetString(), null);
                    }
                }
            }
            return (null, $"HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
    }

    private async Task<(string? Version, string? Date, string? Url, string? DownloadUrl, string? Error)> FetchDeepSeekHarnessReleaseAsync(
        string? installedExePath,
        CancellationToken ct)
    {
        var (feedBaseUrl, channel) = ReadDeepSeekUpdateFeed(installedExePath);
        var errors = new List<string>();

        // 1. 优先读取官方 electron-updater 清单（stable.yml，回退 latest.yml）
        var feedNames = string.Equals(channel, "latest", StringComparison.OrdinalIgnoreCase)
            ? new[] { "latest.yml" }
            : new[] { $"{channel}.yml", "latest.yml" };

        foreach (var fileName in feedNames)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(10));
                string feedUrl = new Uri(new Uri(feedBaseUrl), fileName).ToString();
                using var resp = await _httpClientFactory().GetAsync(feedUrl, cts.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    errors.Add($"{fileName}: HTTP {(int)resp.StatusCode}");
                    continue;
                }
                string yaml = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                var (ver, path, date) = AiToolVersionParser.ParseElectronUpdaterYaml(yaml);
                if (!string.IsNullOrWhiteSpace(ver))
                {
                    string? dlUrl = !string.IsNullOrWhiteSpace(path)
                        ? (path.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                            ? path
                            : new Uri(new Uri(feedBaseUrl), path).ToString())
                        : null;
                    return (ver, date, "https://github.com/deepseek-ai/deepseek-harness/releases", dlUrl, null);
                }
            }
            catch (Exception ex)
            {
                errors.Add($"{fileName}: {ex.Message}");
            }
        }

        // 2. 官方 feed 不可达时回退 GitHub Releases 列表（兼容预发布版 rc）
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            using var req = new HttpRequestMessage(HttpMethod.Get, DeepSeekReleasesApiUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", "AIToolManager");
            using var resp = await _httpClientFactory().SendAsync(req, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                errors.Add($"GitHub: HTTP {(int)resp.StatusCode}");
                return (null, null, null, null, string.Join("; ", errors));
            }
            string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                JsonElement? bestStable = null;
                JsonElement? bestAny = null;
                foreach (var rel in doc.RootElement.EnumerateArray())
                {
                    if (rel.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) continue;
                    bestAny ??= rel;
                    bool isPre = rel.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True;
                    if (!isPre) { bestStable ??= rel; break; }
                }
                var chosen = bestStable ?? bestAny;
                if (chosen is { } item)
                {
                    string? tag = item.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
                    string? htmlUrl = item.TryGetProperty("html_url", out var h) ? h.GetString() : null;
                    string? pubAt = item.TryGetProperty("published_at", out var pub) ? pub.GetString() : null;
                    string? dlUrl = null;
                    if (item.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
                    {
                        string? fallbackExe = null;
                        foreach (var a in assets.EnumerateArray())
                        {
                            string? name = a.TryGetProperty("name", out var an) ? an.GetString() : null;
                            string? browserUrl = a.TryGetProperty("browser_download_url", out var au) ? au.GetString() : null;
                            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(browserUrl)) continue;
                            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                            fallbackExe ??= browserUrl;
                            if (name.Contains("x64", StringComparison.OrdinalIgnoreCase)
                                || name.Contains("win", StringComparison.OrdinalIgnoreCase)
                                || name.Contains("setup", StringComparison.OrdinalIgnoreCase))
                            {
                                dlUrl = browserUrl;
                                break;
                            }
                        }
                        dlUrl ??= fallbackExe;
                    }
                    return (AiToolVersionParser.ExtractVersion(tag), pubAt, htmlUrl, dlUrl, null);
                }
            }
        }
        catch (Exception ex)
        {
            errors.Add($"GitHub: {ex.Message}");
        }

        return (null, null, null, null, string.Join("; ", errors));
    }

    private static (string FeedBaseUrl, string Channel) ReadDeepSeekUpdateFeed(string? installedExePath)
    {
        string baseUrl = DeepSeekDefaultFeedBaseUrl;
        string channel = "stable";
        try
        {
            if (!string.IsNullOrWhiteSpace(installedExePath))
            {
                string? dir = Path.GetDirectoryName(installedExePath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    string updateYml = Path.Combine(dir, "resources", "app-update.yml");
                    if (File.Exists(updateYml))
                    {
                        foreach (var raw in File.ReadLines(updateYml))
                        {
                            string line = raw.Trim();
                            if (line.StartsWith("url:", StringComparison.OrdinalIgnoreCase))
                            {
                                string v = line["url:".Length..].Trim().Trim('\'', '"');
                                if (v.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                                    baseUrl = v.EndsWith('/') ? v : v + "/";
                            }
                            else if (line.StartsWith("channel:", StringComparison.OrdinalIgnoreCase))
                            {
                                string v = line["channel:".Length..].Trim().Trim('\'', '"');
                                if (!string.IsNullOrWhiteSpace(v))
                                    channel = v;
                            }
                        }
                    }
                }
            }
        }
        catch { /* 忽略读取异常，使用默认值 */ }
        return (baseUrl, channel);
    }

    private static (string? Path, string? Version) ProbeLocalDeepSeekHarnessDesktop()
    {
        string? exePath = null;
        string? regDisplayVersion = null;

        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (var candidate in new[]
        {
            Path.Combine(localApp, "Programs", "DeepSeek Harness", "DeepSeek Harness.exe"),
            Path.Combine(pf, "DeepSeek Harness", "DeepSeek Harness.exe"),
        })
        {
            if (File.Exists(candidate)) { exePath = candidate; break; }
        }

        if (OperatingSystem.IsWindows())
        {
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                foreach (var sub in new[]
                {
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                    @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
                })
                {
                    try
                    {
                        using var root = hive.OpenSubKey(sub);
                        if (root is null) continue;
                        foreach (var keyName in root.GetSubKeyNames())
                        {
                            try
                            {
                                using var item = root.OpenSubKey(keyName);
                                var display = item?.GetValue("DisplayName") as string;
                                if (string.IsNullOrWhiteSpace(display)
                                    || !display.Contains("DeepSeek Harness", StringComparison.OrdinalIgnoreCase))
                                    continue;
                                regDisplayVersion ??= item?.GetValue("DisplayVersion") as string;
                                if (exePath is null)
                                {
                                    var loc = (item?.GetValue("InstallLocation") as string)?.Trim().Trim('"');
                                    if (!string.IsNullOrWhiteSpace(loc))
                                    {
                                        var fromLoc = Path.Combine(loc, "DeepSeek Harness.exe");
                                        if (File.Exists(fromLoc)) exePath = fromLoc;
                                    }
                                    var icon = (item?.GetValue("DisplayIcon") as string)?.Split(',')[0].Trim().Trim('"');
                                    if (exePath is null && !string.IsNullOrWhiteSpace(icon) && File.Exists(icon))
                                        exePath = icon;
                                }
                            }
                            catch { }
                        }
                    }
                    catch { }
                }
            }
        }

        if (exePath is null)
        {
            try
            {
                foreach (var p in Process.GetProcessesByName("DeepSeek Harness"))
                {
                    using (p)
                    {
                        try
                        {
                            var file = p.MainModule?.FileName;
                            if (!string.IsNullOrWhiteSpace(file) && File.Exists(file))
                            {
                                exePath = file;
                                break;
                            }
                        }
                        catch { }
                    }
                }
            }
            catch { }
        }

        string? version = null;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            string? dir = Path.GetDirectoryName(exePath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                // 优先读取 runtime.json 中的 desktopVersion（完整保留如 0.4.0-rc.1 预发布后缀）
                try
                {
                    string rtJson = Path.Combine(dir, "resources", "runtime", "primary-runtime", "runtime.json");
                    if (File.Exists(rtJson))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(rtJson));
                        if (doc.RootElement.TryGetProperty("desktopVersion", out var dv))
                            version = AiToolVersionParser.ExtractVersion(dv.GetString());
                    }
                }
                catch { }
            }

            if (version is null && File.Exists(exePath))
            {
                try
                {
                    // 注意：DeepSeek Harness.exe 的 ProductVersion 被截断为 0.4.0.0，FileVersion 才完整保留 0.4.0-rc.1
                    var fvi = FileVersionInfo.GetVersionInfo(exePath);
                    version = AiToolVersionParser.ExtractVersion(fvi.FileVersion)
                              ?? AiToolVersionParser.ExtractVersion(regDisplayVersion)
                              ?? AiToolVersionParser.ExtractVersion(fvi.ProductVersion);
                }
                catch { }
            }
        }

        version ??= AiToolVersionParser.ExtractVersion(regDisplayVersion);
        return (exePath, version);
    }

    private async Task<(string? Version, string? Date, string? Url, string? Error)> FetchSelfLatestReleaseAsync(CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(12));
            using var req = new HttpRequestMessage(HttpMethod.Get, SelfLatestReleaseApiUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", "AIToolManager");
            using var resp = await _httpClientFactory().SendAsync(req, cts.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (null, null, null, $"HTTP {(int)resp.StatusCode}");

            string json = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            string? tag = doc.RootElement.TryGetProperty("tag_name", out var t) ? t.GetString() : null;
            string? url = doc.RootElement.TryGetProperty("html_url", out var u) ? u.GetString() : null;
            string? date = doc.RootElement.TryGetProperty("published_at", out var p) ? p.GetString() : null;
            return (AiToolVersionParser.ExtractVersion(tag), date, url, null);
        }
        catch (Exception ex)
        {
            return (null, null, null, ex.Message);
        }
    }

    private static string? TryReadMsixVersion(string exeOrDirPath)
    {
        try
        {
            string? dir = Directory.Exists(exeOrDirPath) ? exeOrDirPath : Path.GetDirectoryName(exeOrDirPath);
            for (int depth = 0; depth < 3 && !string.IsNullOrWhiteSpace(dir); depth++)
            {
                string manifest = Path.Combine(dir, "AppxManifest.xml");
                if (File.Exists(manifest))
                {
                    var doc = XDocument.Load(manifest);
                    var identity = doc.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "Identity");
                    var ver = identity?.Attribute("Version")?.Value;
                    if (!string.IsNullOrWhiteSpace(ver)) return ver.Trim();
                }
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch { /* ignore */ }
        return null;
    }

    private string? ResolveNpmCommandPath()
    {
        string? fromResolver = _commandResolver("npm.cmd") ?? _commandResolver("npm");
        if (!string.IsNullOrWhiteSpace(fromResolver)) return fromResolver;
        if (_useCustomCommandResolver) return null;

        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var candidates = new[]
        {
            Path.Combine(pf, "nodejs", "npm.cmd"),
            Path.Combine(pf86, "nodejs", "npm.cmd"),
            Path.Combine(local, "Programs", "nodejs", "npm.cmd"),
            Path.Combine(home, "scoop", "shims", "npm.cmd"),
            Path.Combine(home, ".volta", "bin", "npm.cmd"),
            Path.Combine(appData, "nvm", "current", "npm.cmd"),
            Path.Combine(appData, "npm", "npm.cmd"),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private string? ResolveCliEntryPath(string commandName)
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrWhiteSpace(appData))
        {
            var npmDir = Path.Combine(appData, "npm");
            foreach (var ext in new[] { ".cmd", ".exe" })
            {
                var candidate = Path.Combine(npmDir, commandName + ext);
                if (File.Exists(candidate)) return candidate;
            }
        }

        if (!string.IsNullOrWhiteSpace(_nativeBinInstallRoot))
        {
            var standalone = Path.Combine(_nativeBinInstallRoot, commandName, commandName + ".exe");
            if (File.Exists(standalone)) return standalone;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            var nativeLocalBin = Path.Combine(home, ".local", "bin", commandName + ".exe");
            if (File.Exists(nativeLocalBin)) return nativeLocalBin;
        }

        return _commandResolver(commandName + ".exe")
               ?? _commandResolver(commandName + ".cmd")
               ?? _commandResolver(commandName);
    }

    private string DetectCliInstallSource(string? path, string commandName)
    {
        if (string.IsNullOrWhiteSpace(path)) return "未安装";
        if (!string.IsNullOrWhiteSpace(_nativeBinInstallRoot))
        {
            string expectedStandalone = Path.Combine(_nativeBinInstallRoot, commandName, commandName + ".exe");
            if (string.Equals(Path.GetFullPath(path), Path.GetFullPath(expectedStandalone), StringComparison.OrdinalIgnoreCase))
                return "GitHub 原生";
        }
        if (path.Contains(@"\.local\bin\", StringComparison.OrdinalIgnoreCase)) return "官方原生";
        if (path.Contains(@"\npm\", StringComparison.OrdinalIgnoreCase)) return "npm";
        if (path.Contains(@"\WinGet\", StringComparison.OrdinalIgnoreCase)) return "winget";
        return "本地";
    }

    private static void EnsureDirectoryInUserPath(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !OperatingSystem.IsWindows()) return;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey("Environment", writable: true);
            if (key is not null)
            {
                var existing = key.GetValue("Path", "", RegistryValueOptions.DoNotExpandEnvironmentNames) as string ?? "";
                var parts = existing.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (!parts.Any(p => string.Equals(p.TrimEnd('\\'), directory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                {
                    string updated = string.IsNullOrWhiteSpace(existing) ? directory : existing.TrimEnd(';') + ";" + directory;
                    key.SetValue("Path", updated, RegistryValueKind.ExpandString);
                }
            }
        }
        catch { /* 忽略注册表异常 */ }

        try
        {
            var procPath = Environment.GetEnvironmentVariable("PATH") ?? "";
            var parts = procPath.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!parts.Any(p => string.Equals(p.TrimEnd('\\'), directory.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
            {
                Environment.SetEnvironmentVariable("PATH", string.IsNullOrWhiteSpace(procPath) ? directory : procPath.TrimEnd(Path.PathSeparator) + Path.PathSeparator + directory);
            }
        }
        catch { }
    }

    private static string? ResolveCommandInPath(string fileName)
    {
        foreach (var dir in ClientDiscoveryService.EnumerateLivePathDirectories())
        {
            try
            {
                var full = Path.Combine(dir, fileName);
                if (File.Exists(full)) return full;
            }
            catch { }
        }
        return null;
    }

    private static Dictionary<string, string> BuildProxyEnvironment(string? proxyUrl)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            env["HTTP_PROXY"] = proxyUrl;
            env["HTTPS_PROXY"] = proxyUrl;
            env["ALL_PROXY"] = proxyUrl;
            env["http_proxy"] = proxyUrl;
            env["https_proxy"] = proxyUrl;
            env["all_proxy"] = proxyUrl;
            env["NO_PROXY"] = EnvNoProxyList;
            env["no_proxy"] = EnvNoProxyList;
        }
        return env;
    }

    private static void DefaultOpenExternal(string target)
    {
        Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
    }

    private void NotifyChanged()
    {
        try { SnapshotsChanged?.Invoke(GetSnapshots()); }
        catch { /* ignore */ }
    }
}
