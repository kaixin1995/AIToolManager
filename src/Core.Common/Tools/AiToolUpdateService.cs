using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Core.Common.Config;
using Core.Common.Discovery;
using Core.Common.Logging;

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
        Func<HttpClient>? downloadHttpClientFactory = null)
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

            // 并行探测远端最新版（每源独立超时与容错）
            var agTask = FetchAntigravityReleasesAsync(ct);
            var selfTask = FetchSelfLatestReleaseAsync(ct);
            var npmTasks = _catalog
                .Where(d => !string.IsNullOrWhiteSpace(d.NpmPackageName))
                .Select(d => d.NpmPackageName!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToDictionary(pkg => pkg, pkg => FetchNpmLatestVersionAsync(pkg, ct), StringComparer.OrdinalIgnoreCase);

            var localTasks = _catalog.Select(def => ProbeLocalToolAsync(def, discovery, ct)).ToList();

            await Task.WhenAll(localTasks).ConfigureAwait(false);
            await Task.WhenAll(agTask, selfTask).ConfigureAwait(false);
            await Task.WhenAll(npmTasks.Values).ConfigureAwait(false);

            var (agLatestMap, agError) = agTask.Result;
            var (selfLatest, selfDate, selfUrl, selfError) = selfTask.Result;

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

    private async Task<AiToolActionResult> InstallOrUpgradeNpmOrWingetAsync(
        AiToolDefinition def,
        AiToolStatusSnapshot? current,
        Dictionary<string, string> env,
        Action<string> emit,
        StringBuilder logBuf,
        CancellationToken ct)
    {
        string? npmPath = ResolveCommandInPath("npm.cmd") ?? ResolveCommandInPath("npm");
        string? wingetPath = ResolveCommandInPath("winget.exe") ?? ResolveCommandInPath("winget");

        bool useWinget = !string.IsNullOrWhiteSpace(def.WingetId)
            && (current?.InstallSource == "winget" || string.IsNullOrWhiteSpace(npmPath))
            && !string.IsNullOrWhiteSpace(wingetPath);

        if (useWinget)
        {
            string actionVerb = current?.IsInstalled == true ? "upgrade" : "install";
            emit($"[run] winget {actionVerb} --id {def.WingetId} --exact");
            var args = new[] { actionVerb, "--id", def.WingetId!, "--exact", "--accept-source-agreements", "--accept-package-agreements" };
            var output = await _runner.RunAsync(new ToolCommandRequest(wingetPath!, args, null, env, 600), emit, ct).ConfigureAwait(false);
            bool ok = !output.TimedOut && output.ExitCode == 0;
            return new AiToolActionResult(
                ok,
                ok ? $"{def.DisplayName} 已通过 winget {(current?.IsInstalled == true ? "升级" : "安装")}完成"
                   : $"{def.DisplayName} winget 操作失败（退出码 {output.ExitCode}）",
                logBuf.ToString().Trim());
        }

        if (string.IsNullOrWhiteSpace(npmPath) || string.IsNullOrWhiteSpace(def.NpmPackageName))
        {
            return new AiToolActionResult(false, "未检测到 npm（请先安装 Node.js）", logBuf.ToString().Trim());
        }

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
                        ver = AiToolVersionParser.ExtractVersion(fvi.ProductVersion)
                              ?? AiToolVersionParser.ExtractVersion(fvi.FileVersion);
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
                string source = path is null ? "未安装"
                    : path.Contains(@"\npm\", StringComparison.OrdinalIgnoreCase) ? "npm"
                    : path.Contains(@"\WinGet\", StringComparison.OrdinalIgnoreCase) ? "winget"
                    : "本地";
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
            string url = $"https://registry.npmjs.org/{packageName}/latest";
            string json = await _httpClientFactory().GetStringAsync(url, cts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            string? ver = doc.RootElement.TryGetProperty("version", out var v) ? v.GetString() : null;
            return (ver, null);
        }
        catch (Exception ex)
        {
            return (null, ex.Message);
        }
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

    private static string? ResolveCliEntryPath(string commandName)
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
        return ResolveCommandInPath(commandName + ".exe")
               ?? ResolveCommandInPath(commandName + ".cmd")
               ?? ResolveCommandInPath(commandName);
    }

    private static string? ResolveCommandInPath(string fileName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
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
