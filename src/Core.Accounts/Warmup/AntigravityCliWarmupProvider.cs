using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Core.Accounts.AiToolSync;
using Core.Accounts.Models;
using Core.Accounts.OAuth;
using Core.Accounts.Quota;
using Core.Accounts.Storage;
using Core.Common.Config;
using Core.Common.Discovery;
using Core.Common.Io;
using Core.Common.Logging;

namespace Core.Accounts.Warmup;

public sealed record AgyCliInvocation(
    string ExecutablePath,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    int TimeoutSeconds);

public sealed record AgyCliProcessOutput(
    int ExitCode,
    string StdOut,
    string StdErr,
    bool TimedOut,
    long DurationMs);

public interface IAgyCliRunner
{
    Task<AgyCliProcessOutput> RunAsync(AgyCliInvocation invocation, CancellationToken ct = default);
}

/// <summary>默认 agy.exe 进程执行器：隔离环境变量、无窗口启动、超时整树终止。</summary>
public sealed class ProcessAgyCliRunner : IAgyCliRunner
{
    private static readonly string[] EnvKeysToClear =
    {
        "GEMINI_API_KEY",
        "GOOGLE_API_KEY",
        "GOOGLE_CLOUD_PROJECT",
        "GCLOUD_PROJECT",
        "CLOUDSDK_CORE_PROJECT",
    };

    public async Task<AgyCliProcessOutput> RunAsync(AgyCliInvocation invocation, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var psi = new ProcessStartInfo
        {
            FileName = invocation.ExecutablePath,
            WorkingDirectory = invocation.WorkingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var arg in invocation.Arguments)
            psi.ArgumentList.Add(arg);

        foreach (var key in EnvKeysToClear)
            psi.Environment.Remove(key);

        foreach (var (k, v) in invocation.EnvironmentVariables)
            psi.Environment[k] = v;

        using var proc = new Process { StartInfo = psi };
        if (!proc.Start())
        {
            sw.Stop();
            return new AgyCliProcessOutput(-1, "", "无法启动 agy CLI 进程", false, sw.ElapsedMilliseconds);
        }

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(invocation.TimeoutSeconds, 10, 300)));

        bool timedOut = false;
        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            timedOut = true;
            TryKillTree(proc);
        }
        catch (OperationCanceledException)
        {
            TryKillTree(proc);
            throw;
        }

        string stdout = "";
        string stderr = "";
        try { stdout = await stdoutTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }
        try { stderr = await stderrTask.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { }

        sw.Stop();
        int exitCode = timedOut ? -1 : proc.ExitCode;
        return new AgyCliProcessOutput(exitCode, stdout, stderr, timedOut, sw.ElapsedMilliseconds);
    }

    private static void TryKillTree(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch { /* 进程可能已退出 */ }
    }
}

/// <summary>
/// Antigravity (agy CLI) 隔离凭证唤醒执行器：
/// 通过 AGY_ADC_AUTH=1 + GOOGLE_APPLICATION_CREDENTIALS(临时 adc.json) + ANTIGRAVITY_PROJECT_ID
/// + 独立 USERPROFILE/HOME/APPDATA/LOCALAPPDATA，与桌面版 Windows 凭据管理器及 ~/.gemini/ 完全物理隔离。
/// </summary>
public sealed class AntigravityCliWarmupProvider : IWarmupProvider
{
    private const string EnvNoProxyList = "localhost,127.0.0.1,::1,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16,*.local";

    public static readonly IReadOnlyList<string> BuiltinFallbackModels = new[]
    {
        "gemini-4-carbon-low",
        "gemini-4-carbon-medium",
        "gemini-4-carbon-high",
        "gemini-4-hydrogen-low",
        "gemini-4-hydrogen-medium",
        "gemini-4-neon-low",
        "gemini-4-neon-medium",
        "gemini-3.8-flash-low",
        "gemini-3.8-pro-low",
    };

    private static readonly Regex ModelIdRegex = new(@"^[a-z0-9][a-z0-9._-]{3,}$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly Func<AppConfig> _configProvider;
    private readonly AccountStore _accountStore;
    private readonly Func<QuotaRefresher> _quotaRefresherProvider;
    private readonly AiToolSyncClient _aiToolClient;
    private readonly Func<int?> _relayPortProvider;
    private readonly string _profilesRoot;
    private readonly IAgyCliRunner _runner;

    public WarmupProviderKind Kind => WarmupProviderKind.Antigravity;
    public bool IsImplemented => true;
    public string DisplayName => "Antigravity (agy CLI)";

    public AntigravityCliWarmupProvider(
        Func<AppConfig> configProvider,
        AccountStore accountStore,
        Func<QuotaRefresher> quotaRefresherProvider,
        AiToolSyncClient aiToolClient,
        Func<int?> relayPortProvider,
        string profilesRoot,
        IAgyCliRunner? runner = null)
    {
        _configProvider = configProvider;
        _accountStore = accountStore;
        _quotaRefresherProvider = quotaRefresherProvider;
        _aiToolClient = aiToolClient;
        _relayPortProvider = relayPortProvider;
        _profilesRoot = profilesRoot;
        _runner = runner ?? new ProcessAgyCliRunner();
    }

    public string WorkspaceDirectory => Path.Combine(_profilesRoot, "workspace");

    public string GetProfileDirectory(WarmupAccountCandidate candidate)
    {
        string key = $"{(candidate.IsAiToolManaged ? "aitool" : "local")}:{candidate.Id}";
        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..12].ToLowerInvariant();
        return Path.Combine(_profilesRoot, "antigravity", hash);
    }

    public string? ResolveAgyExecutablePath()
    {
        var cfg = _configProvider();
        var manual = string.IsNullOrWhiteSpace(cfg.Proxy?.Targets?.CliPath)
            ? cfg.Paths?.CliExecutable
            : cfg.Proxy.Targets.CliPath;

        var discovered = ClientDiscoveryService.DiscoverCli(manual);
        if (discovered.IsFound && !string.IsNullOrWhiteSpace(discovered.PrimaryPath) && File.Exists(discovered.PrimaryPath))
            return discovered.PrimaryPath;

        // 额外兜底：%LOCALAPPDATA%\agy\bin\agy.exe（部分安装方式未写入管理器继承的 PATH）
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localAppData))
        {
            var fallback = Path.Combine(localAppData, "agy", "bin", "agy.exe");
            if (File.Exists(fallback)) return fallback;
        }

        return null;
    }

    public async Task<IReadOnlyList<WarmupAccountCandidate>> ListCandidatesAsync(CancellationToken ct = default)
    {
        var cfg = _configProvider();
        var sync = cfg.AiToolSync;
        if (sync?.Enabled == true)
        {
            string? token = SyncTokenProtector.Unprotect(sync.ProtectedSyncToken);
            if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(sync.BaseUrl))
                return Array.Empty<WarmupAccountCandidate>();

            try
            {
                var remote = await _aiToolClient.ListGoogleAccountsAsync(sync.BaseUrl, token, sync.ClientId, ct).ConfigureAwait(false);
                return remote.Select(WarmupAccountCandidate.FromGoogleAiToolDto).ToList();
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[warmup] 拉取 AI-Tool Antigravity 候选账号失败：{ex.Message}");
                return Array.Empty<WarmupAccountCandidate>();
            }
        }

        return await Task.Run(() =>
            _accountStore.ListAll().Select(WarmupAccountCandidate.FromLocalAccount).ToList(), ct).ConfigureAwait(false);
    }

    public async Task<WarmupExecutionResult> ExecuteWarmupAsync(
        WarmupAccountCandidate candidate,
        string model,
        string prompt,
        int timeoutSeconds,
        CancellationToken ct = default)
    {
        string? exePath = ResolveAgyExecutablePath();
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return new WarmupExecutionResult(
                false, prompt, "", 0, null,
                "未找到 agy CLI 可执行文件，请在「进程代理」页手动指定 agy.exe 路径");
        }

        string effectiveModel = string.IsNullOrWhiteSpace(model)
            ? AntigravityWarmupConfig.DefaultTargetModel
            : model.Trim();
        int effectiveTimeout = Math.Clamp(timeoutSeconds, 15, 300);

        var (cred, credError) = await ResolveCredentialsAsync(candidate, ct).ConfigureAwait(false);
        if (cred is null)
        {
            return new WarmupExecutionResult(false, prompt, "", 0, null, credError ?? "无法解析账号凭据");
        }

        string profileDir = EnsureIsolatedProfile(candidate, cred.MachineId);
        string adcPath = Path.Combine(profileDir, $".adc-warmup-{Guid.NewGuid():N}.json");

        try
        {
            WriteAdcFile(adcPath, cred);
            var env = BuildIsolatedEnvironment(profileDir, adcPath, cred.ProjectId);
            var args = new List<string>
            {
                "-p", prompt,
                "--model", effectiveModel,
                "--disable-slash-commands",
                "--mode", "plan",
                "--output-format", "text",
                "--print-timeout", $"{effectiveTimeout}s",
            };

            var output = await _runner.RunAsync(
                new AgyCliInvocation(exePath, args, WorkspaceDirectory, env, effectiveTimeout + 15),
                ct).ConfigureAwait(false);

            string cleanOut = TrimPreview(output.StdOut);
            string cleanErr = TrimPreview(output.StdErr);

            if (output.TimedOut)
            {
                return new WarmupExecutionResult(
                    false, prompt, cleanOut, output.DurationMs, output.ExitCode,
                    $"agy CLI 执行超时（>{effectiveTimeout}s）", profileDir, true);
            }

            if (output.ExitCode != 0)
            {
                string err = !string.IsNullOrWhiteSpace(cleanErr)
                    ? cleanErr
                    : (!string.IsNullOrWhiteSpace(cleanOut) ? cleanOut : $"agy CLI 退出码 {output.ExitCode}");
                return new WarmupExecutionResult(
                    false, prompt, cleanOut, output.DurationMs, output.ExitCode,
                    err, profileDir, true);
            }

            return new WarmupExecutionResult(
                true, prompt, string.IsNullOrWhiteSpace(cleanOut) ? "(无文本返回)" : cleanOut,
                output.DurationMs, output.ExitCode, null, profileDir, true);
        }
        finally
        {
            ShredAndDeleteFile(adcPath);
        }
    }

    public async Task<IReadOnlyList<string>> DiscoverModelsAsync(CancellationToken ct = default)
    {
        string? exePath = ResolveAgyExecutablePath();
        if (string.IsNullOrWhiteSpace(exePath))
            return BuiltinFallbackModels;

        var candidates = await ListCandidatesAsync(ct).ConfigureAwait(false);
        var cfg = _configProvider();
        var eligible = candidates.FirstOrDefault(c => c.IsHealthy && WarmupPolicyEvaluator.IsAccountEligibleByScope(c, cfg.QuotaWarmup.Antigravity.AccountScope, cfg.QuotaWarmup.Antigravity.SelectedAccountIds))
            ?? candidates.FirstOrDefault(c => c.IsHealthy);

        if (eligible is null)
            return BuiltinFallbackModels;

        var (cred, _) = await ResolveCredentialsAsync(eligible, ct).ConfigureAwait(false);
        if (cred is null)
            return BuiltinFallbackModels;

        string profileDir = EnsureIsolatedProfile(eligible, cred.MachineId);
        string adcPath = Path.Combine(profileDir, $".adc-models-{Guid.NewGuid():N}.json");
        try
        {
            WriteAdcFile(adcPath, cred);
            var env = BuildIsolatedEnvironment(profileDir, adcPath, cred.ProjectId);
            // 注意：agy models 子命令不接受 --log-file 参数
            var output = await _runner.RunAsync(
                new AgyCliInvocation(exePath, new[] { "models" }, WorkspaceDirectory, env, 30),
                ct).ConfigureAwait(false);

            if (output.ExitCode != 0 || string.IsNullOrWhiteSpace(output.StdOut))
                return BuiltinFallbackModels;

            var parsed = ParseModelIds(output.StdOut);
            return parsed.Count > 0 ? parsed : BuiltinFallbackModels;
        }
        catch (Exception ex)
        {
            AppLog.Debug($"[warmup] 探测 agy 可用模型失败：{ex.Message}");
            return BuiltinFallbackModels;
        }
        finally
        {
            ShredAndDeleteFile(adcPath);
        }
    }

    /// <summary>准备独立凭证隔离的交互式 agy CLI 启动参数（绝不修改桌面版凭据管理器或 ~/.gemini/）。</summary>
    public async Task<(InteractiveCliLaunchSpec? Spec, string? Error)> PrepareInteractiveCliLaunchAsync(
        WarmupAccountCandidate candidate,
        string? defaultModel = null,
        CancellationToken ct = default)
    {
        string? exePath = ResolveAgyExecutablePath();
        if (string.IsNullOrWhiteSpace(exePath))
            return (null, "未找到 agy CLI 可执行文件，请在「进程代理」页手动指定 agy.exe 路径");

        var (cred, credError) = await ResolveCredentialsAsync(candidate, ct).ConfigureAwait(false);
        if (cred is null)
            return (null, credError ?? "无法解析账号凭据");

        string profileDir = EnsureIsolatedProfile(candidate, cred.MachineId);
        string adcPath = Path.Combine(profileDir, "interactive-adc.json");
        WriteAdcFile(adcPath, cred);

        var env = BuildIsolatedEnvironment(profileDir, adcPath, cred.ProjectId);
        string args = !string.IsNullOrWhiteSpace(defaultModel)
            ? $"--model \"{defaultModel.Trim()}\""
            : "";

        string label = string.IsNullOrWhiteSpace(candidate.DisplayName) ? candidate.Email : candidate.DisplayName;
        var spec = new InteractiveCliLaunchSpec(
            ExecutablePath: exePath,
            Arguments: args,
            WorkingDirectory: WorkspaceDirectory,
            WindowTitle: $"agy CLI (隔离) - {label}",
            EnvironmentVariables: env,
            ProfileDirectory: profileDir,
            AccountLabel: label);
        return (spec, null);
    }

    public static List<string> ParseModelIds(string stdout)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawLine in stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.Length == 0) continue;
            // 去除常见表格前缀符号（如 "*", "•", "-"）
            line = line.TrimStart('*', '•', '·', '>', ' ');
            if (line.Length == 0) continue;

            var firstToken = line.Split(new[] { ' ', '\t', ',', '|', ':' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (string.IsNullOrWhiteSpace(firstToken)) continue;
            if (!firstToken.Contains('-')) continue;
            if (!ModelIdRegex.IsMatch(firstToken)) continue;
            if (firstToken.StartsWith("model", StringComparison.OrdinalIgnoreCase)
                || firstToken.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                || firstToken.StartsWith("----", StringComparison.Ordinal))
                continue;

            if (seen.Add(firstToken))
                result.Add(firstToken);
        }

        return result;
    }

    private sealed record ResolvedAdcCredentials(
        string ClientId,
        string ClientSecret,
        string RefreshToken,
        string ProjectId,
        string? MachineId);

    private async Task<(ResolvedAdcCredentials? Cred, string? Error)> ResolveCredentialsAsync(
        WarmupAccountCandidate candidate,
        CancellationToken ct)
    {
        var cfg = _configProvider();
        if (candidate.IsAiToolManaged)
        {
            var sync = cfg.AiToolSync;
            string? token = SyncTokenProtector.Unprotect(sync?.ProtectedSyncToken);
            if (sync is null || !sync.Enabled || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(sync.BaseUrl))
                return (null, "AI-Tool 未启用或令牌缺失");

            try
            {
                // 关键风控约束：唤醒任务绝不传递 exclusiveDesktop: true，防止误停用 AI-Tool 代理池账号
                var lease = await _aiToolClient.LeaseGoogleCredentialAsync(
                    sync.BaseUrl, token, sync.ClientId, candidate.Id,
                    forceRefresh: false, exclusiveDesktop: false, ct: ct).ConfigureAwait(false);

                if (string.IsNullOrWhiteSpace(lease.RefreshToken))
                    return (null, "AI-Tool 返回的凭据缺少 refresh_token，请先在 AI-Tool 重新授权");

                if (string.IsNullOrWhiteSpace(lease.ProjectId))
                    return (null, "AI-Tool 租约缺少 Project ID，请先在 AI-Tool 刷新该账号信息");

                var oauthClient = OAuthClients.Personal;
                return (new ResolvedAdcCredentials(
                    oauthClient.ClientId,
                    oauthClient.ClientSecret,
                    lease.RefreshToken,
                    lease.ProjectId.Trim(),
                    lease.DeviceProfile?.MachineId), null);
            }
            catch (Exception ex)
            {
                return (null, $"从 AI-Tool 申请唤醒租约失败：{ex.Message}");
            }
        }

        // 本地独立模式
        var account = await Task.Run(() => _accountStore.GetById(candidate.Id), ct).ConfigureAwait(false);
        if (account is null)
            return (null, "未找到本地账号记录");

        if (string.IsNullOrWhiteSpace(account.Token.RefreshToken))
            return (null, "账号缺少 refresh_token，请重新登录授权");

        var refresher = _quotaRefresherProvider();
        var tokenState = await refresher.EnsureFreshTokenWithStatusAsync(
            account, acc => Task.Run(() => _accountStore.SaveEntityOnly(acc), ct)).ConfigureAwait(false);
        if (!tokenState.Success)
            return (null, $"刷新账号令牌失败：{tokenState.Error}");

        if (string.IsNullOrWhiteSpace(account.Token.ProjectId))
        {
            var outcome = await refresher.RefreshWithAutoRetryAsync(
                account, acc => Task.Run(() => _accountStore.Save(acc), ct)).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(outcome.ProjectId))
                account.Token.ProjectId = outcome.ProjectId;
        }

        if (string.IsNullOrWhiteSpace(account.Token.ProjectId))
            return (null, "账号缺少 Project ID，请先在「账号管理」页刷新一次该账号额度");

        var client = OAuthClients.Get(account.Token.OauthClientKey);
        return (new ResolvedAdcCredentials(
            client.ClientId,
            client.ClientSecret,
            account.Token.RefreshToken,
            account.Token.ProjectId.Trim(),
            account.DeviceProfile?.MachineId), null);
    }

    private string EnsureIsolatedProfile(WarmupAccountCandidate candidate, string? resolvedMachineId)
    {
        Directory.CreateDirectory(WorkspaceDirectory);

        string profileDir = GetProfileDirectory(candidate);
        string cliDir = Path.Combine(profileDir, ".gemini", "antigravity-cli");
        Directory.CreateDirectory(cliDir);
        Directory.CreateDirectory(Path.Combine(profileDir, "AppData", "Roaming"));
        Directory.CreateDirectory(Path.Combine(profileDir, "AppData", "Local"));

        // 1. 隔离 installation_id：优先对齐账号专属 MachineId，否则按账号键生成稳定 GUID
        string installIdPath = Path.Combine(cliDir, "installation_id");
        if (!File.Exists(installIdPath))
        {
            string stableId = !string.IsNullOrWhiteSpace(resolvedMachineId)
                ? resolvedMachineId.Trim()
                : CreateDeterministicGuid($"{candidate.Provider}:{candidate.Id}").ToString();
            AtomicFile.WriteText(installIdPath, stableId);
        }

        // 2. 预信任共享空工作区，避免 agy CLI 首次运行卡在工作区信任提示
        string settingsPath = Path.Combine(cliDir, "settings.json");
        EnsureTrustedWorkspaceSetting(settingsPath, WorkspaceDirectory);

        return profileDir;
    }

    private static void EnsureTrustedWorkspaceSetting(string settingsPath, string workspaceDir)
    {
        try
        {
            var normalized = Path.GetFullPath(workspaceDir);
            var existing = File.Exists(settingsPath)
                ? JsonSerializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(settingsPath)) ?? new()
                : new Dictionary<string, object>();

            if (existing.TryGetValue("trustedWorkspaces", out var obj)
                && obj is JsonElement el
                && el.ValueKind == JsonValueKind.Array)
            {
                var list = el.EnumerateArray()
                    .Select(item => item.GetString())
                    .Where(s => !string.IsNullOrWhiteSpace(s))
                    .Cast<string>()
                    .ToList();
                if (list.Any(s => string.Equals(Path.GetFullPath(s), normalized, StringComparison.OrdinalIgnoreCase)))
                    return;
                list.Add(normalized);
                existing["trustedWorkspaces"] = list;
            }
            else
            {
                existing["trustedWorkspaces"] = new[] { normalized };
            }

            AtomicFile.WriteText(settingsPath, JsonSerializer.Serialize(existing, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            AppLog.Debug($"[warmup] 写入隔离 CLI settings.json 失败：{ex.Message}");
        }
    }

    private static void WriteAdcFile(string adcPath, ResolvedAdcCredentials cred)
    {
        var payload = new
        {
            type = "authorized_user",
            client_id = cred.ClientId,
            client_secret = cred.ClientSecret,
            refresh_token = cred.RefreshToken,
            quota_project_id = cred.ProjectId,
        };
        string json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        AtomicFile.WriteText(adcPath, json);
    }

    private Dictionary<string, string> BuildIsolatedEnvironment(string profileDir, string adcPath, string projectId)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["AGY_ADC_AUTH"] = "1",
            ["GOOGLE_APPLICATION_CREDENTIALS"] = adcPath,
            ["ANTIGRAVITY_PROJECT_ID"] = projectId,
            ["USERPROFILE"] = profileDir,
            ["HOME"] = profileDir,
            ["APPDATA"] = Path.Combine(profileDir, "AppData", "Roaming"),
            ["LOCALAPPDATA"] = Path.Combine(profileDir, "AppData", "Local"),
        };

        int? relayPort = _relayPortProvider();
        if (relayPort is int port && port > 0)
        {
            string httpUrl = $"http://127.0.0.1:{port}";
            string socksUrl = $"socks5://127.0.0.1:{port}";
            env["HTTP_PROXY"] = httpUrl;
            env["HTTPS_PROXY"] = httpUrl;
            env["ALL_PROXY"] = socksUrl;
            env["http_proxy"] = httpUrl;
            env["https_proxy"] = httpUrl;
            env["all_proxy"] = socksUrl;
            env["NO_PROXY"] = EnvNoProxyList;
            env["no_proxy"] = EnvNoProxyList;
        }
        else
        {
            var cfg = _configProvider();
            var mode = cfg.Proxy?.EffectiveSelfProxyMode;
            if (mode == SelfProxyModes.Upstream && cfg.Proxy?.Upstream is { Port: > 0 } up && !string.IsNullOrWhiteSpace(up.Host))
            {
                string auth = !string.IsNullOrWhiteSpace(up.Username)
                    ? $"{Uri.EscapeDataString(up.Username)}:{Uri.EscapeDataString(up.Password ?? "")}@"
                    : "";
                string scheme = string.Equals(up.Type, "http", StringComparison.OrdinalIgnoreCase) ? "http" : "socks5";
                string proxyUrl = $"{scheme}://{auth}{up.Host}:{up.Port}";
                // Go net/http 读取 HTTP(S)_PROXY 且原生支持 socks5://，但不识别 ALL_PROXY，故两种上游均同步写入
                env["HTTP_PROXY"] = proxyUrl;
                env["HTTPS_PROXY"] = proxyUrl;
                env["http_proxy"] = proxyUrl;
                env["https_proxy"] = proxyUrl;
                env["ALL_PROXY"] = proxyUrl;
                env["all_proxy"] = proxyUrl;
                env["NO_PROXY"] = EnvNoProxyList;
                env["no_proxy"] = EnvNoProxyList;
            }
        }

        return env;
    }

    private static Guid CreateDeterministicGuid(string seed)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        var bytes = new byte[16];
        Array.Copy(hash, bytes, 16);
        // RFC 4122 v4 variant bits
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    private static void ShredAndDeleteFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var len = new FileInfo(path).Length;
            if (len > 0)
            {
                var zeros = new byte[Math.Min(len, 65536)];
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None);
                long remaining = len;
                while (remaining > 0)
                {
                    int chunk = (int)Math.Min(remaining, zeros.Length);
                    fs.Write(zeros, 0, chunk);
                    remaining -= chunk;
                }
                fs.Flush(flushToDisk: false);
            }
            File.Delete(path);
        }
        catch
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }
    }

    private static string TrimPreview(string? text, int maxLen = 180)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var single = string.Join(" ", text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)).Trim();
        return single.Length <= maxLen ? single : single[..maxLen] + "…";
    }
}
