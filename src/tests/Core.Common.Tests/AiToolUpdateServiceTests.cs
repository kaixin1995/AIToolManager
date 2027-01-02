using System.Net;
using System.Text;
using Core.Common.Config;
using Core.Common.Tools;
using Xunit;

namespace Core.Common.Tests;

public class AiToolUpdateServiceTests
{
    [Fact]
    public void VersionParser_ExtractsComparesAndDetectsUpdates()
    {
        Assert.Equal("0.172.0", AiToolVersionParser.ExtractVersion("codex-cli 0.172.0"));
        Assert.Equal("2.1.332", AiToolVersionParser.ExtractVersion("2.1.332 (Claude Code)"));
        Assert.Equal("1.0.0.20", AiToolVersionParser.ExtractVersion("v1.0.0.20"));

        Assert.Equal(0, AiToolVersionParser.Compare("2.43.1.0", "2.43.1"));
        Assert.True(AiToolVersionParser.IsUpdateAvailable("0.172.0", "0.180.0"));
        Assert.True(AiToolVersionParser.IsUpdateAvailable("1.0.0.19", "1.0.0.20"));
        Assert.False(AiToolVersionParser.IsUpdateAvailable("1.6.7", "1.6.7"));
        Assert.False(AiToolVersionParser.IsUpdateAvailable("1.6.8", "1.6.7"));
        Assert.True(AiToolVersionParser.IsUpdateAvailable("1.0.0-beta.1", "1.0.0"));
    }

    [Fact]
    public void VersionParser_ExtractsAntigravityDesktopWinX64Url()
    {
        string md = """
            **Windows:**
            [Download for x64](https://storage.googleapis.com/antigravity-public/antigravity-hub/2.44.0-123456789/windows-x64/Antigravity-x64.exe)
            """;
        Assert.Equal(
            "https://storage.googleapis.com/antigravity-public/antigravity-hub/2.44.0-123456789/windows-x64/Antigravity-x64.exe",
            AiToolVersionParser.ExtractAntigravityDesktopWinX64Url(md));
    }

    [Fact]
    public async Task CheckAllAsync_ParsesRemoteFeedsAndIsolatesFailures()
    {
        var cfg = new AppConfig();
        bool persisted = false;

        var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("antigravity.google/api/releases.json"))
            {
                return JsonResp("""
                    {
                      "latest": {
                        "hub": { "version": "9.9.9", "date": "2027-01-01", "url": "/docs/changelog/?tab=app" },
                        "cli": { "version": "9.8.7", "date": "2027-01-01", "url": "/docs/changelog/?tab=cli" }
                      }
                    }
                    """);
            }
            if (url.Contains("registry.npmjs.org/@openai/codex/latest"))
                return JsonResp("""{ "version": "9.0.0" }""");
            if (url.Contains("api.github.com/repos/kaixin1995/AIToolManager/releases/latest"))
                return JsonResp("""{ "tag_name": "v1.0.0.99", "html_url": "https://github.com/kaixin1995/AIToolManager/releases/tag/v1.0.0.99" }""");
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        using var svc = new AiToolUpdateService(
            () => cfg,
            () => persisted = true,
            () => new HttpClient(handler),
            () => "http://127.0.0.1:27890",
            () => "1.0.0.20",
            new StubRunner(_ => new ToolCommandOutput(0, "1.0.0", "", false)));

        var snapshots = await svc.CheckAllAsync();
        Assert.True(persisted);
        Assert.NotNull(cfg.ToolUpdates.LastCheckedUtc);

        var self = Assert.Single(snapshots, s => s.Id == "aitoolmanager-self");
        Assert.True(self.IsInstalled);
        Assert.Equal("1.0.0.20", self.LocalVersion);
        Assert.Equal("1.0.0.99", self.LatestVersion);
        Assert.True(self.UpdateAvailable);

        var codex = Assert.Single(snapshots, s => s.Id == "codex-cli");
        Assert.Equal("9.0.0", codex.LatestVersion);
        Assert.Null(codex.CheckError);

        // 即使其他 npm 接口 500 也不应影响其余工具结果
        var claude = Assert.Single(snapshots, s => s.Id == "claude-code");
        Assert.NotNull(claude.CheckError);
    }

    [Fact]
    public async Task InstallOrUpgradeAsync_InjectsProxyEnvAndRunsExpectedCommands()
    {
        var cfg = new AppConfig();
        var recorded = new List<ToolCommandRequest>();

        var runner = new StubRunner(req =>
        {
            recorded.Add(req);
            return new ToolCommandOutput(0, "ok", "", false);
        });

        string? launchedInstaller = null;
        var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("getting-started.md"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "[x64](https://storage.googleapis.com/antigravity-public/antigravity-hub/2.44.0-99/windows-x64/Antigravity-x64.exe)",
                        Encoding.UTF8, "text/markdown"),
                };
            }
            if (url.EndsWith("Antigravity-x64.exe"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(Encoding.ASCII.GetBytes("FAKEEXE")),
                };
            }
            if (url.Contains("cli/install.ps1"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("Write-Host 'stub install'", Encoding.UTF8, "text/plain"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var catalog = new[]
        {
            new AiToolDefinition("codex-cli", "Codex CLI", AiToolCategory.CoreClient, "", AiToolInstallMethod.NpmGlobalOrWinget, NpmPackageName: "@openai/codex", CliCommandName: "codex"),
            new AiToolDefinition("agy-cli", "agy", AiToolCategory.CoreClient, "", AiToolInstallMethod.AgyCliInstallerOrUpdater, CliCommandName: "agy"),
            new AiToolDefinition("antigravity-desktop", "Antigravity Desktop", AiToolCategory.CoreClient, "", AiToolInstallMethod.AntigravityDesktopDownloader),
        };

        using var svc = new AiToolUpdateService(
            () => cfg,
            () => { },
            () => new HttpClient(handler),
            () => "http://127.0.0.1:27890",
            () => "1.0.0.21",
            runner,
            launchInstallerHandler: p => launchedInstaller = p,
            catalog: catalog);

        var desktopRes = await svc.InstallOrUpgradeAsync("antigravity-desktop");
        Assert.True(desktopRes.Success);
        Assert.NotNull(launchedInstaller);
        Assert.True(File.Exists(launchedInstaller!));
        try { File.Delete(launchedInstaller!); } catch { }

        // 测试 agy 未安装时优先通过 HttpClient 预下载 install.ps1 并以 -File 执行，同时注入代理
        var agyRes = await svc.InstallOrUpgradeAsync("agy-cli");
        Assert.True(agyRes.Success);
        var agyCmd = Assert.Single(recorded, r => r.FileName == "powershell.exe");
        Assert.Equal("http://127.0.0.1:27890", agyCmd.EnvironmentVariables["HTTPS_PROXY"]);
        Assert.Contains("-File", agyCmd.Arguments);
    }

    [Fact]
    public async Task ProbeLocalOnlyAsync_PreservesExistingLatestVersionWithoutHttpCalls()
    {
        var cfg = new AppConfig();
        int httpCalls = 0;
        var handler = new StubHttpHandler(_ =>
        {
            httpCalls++;
            return JsonResp("""{ "tag_name": "v9.9.9" }""");
        });

        var catalog = new[]
        {
            new AiToolDefinition("aitoolmanager-self", "AIToolManager", AiToolCategory.SelfApp, "", AiToolInstallMethod.GitHubSelfRelease),
        };

        using var svc = new AiToolUpdateService(
            () => cfg,
            () => { },
            () => new HttpClient(handler),
            () => null,
            () => "1.0.0.20",
            catalog: catalog);

        var first = await svc.CheckAllAsync();
        int callsAfterCheck = httpCalls;
        Assert.Equal("9.9.9", first[0].LatestVersion);
        Assert.True(first[0].UpdateAvailable);

        var localOnly = await svc.ProbeLocalOnlyAsync();
        Assert.Equal(callsAfterCheck, httpCalls);
        Assert.Equal("9.9.9", localOnly[0].LatestVersion);
        Assert.True(localOnly[0].UpdateAvailable);
        Assert.True(localOnly[0].CheckedAtUtc > DateTimeOffset.MinValue);
    }

    private static HttpResponseMessage JsonResp(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> fn) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(fn(request));
    }

    private sealed class StubRunner(Func<ToolCommandRequest, ToolCommandOutput> fn) : IToolCommandRunner
    {
        public Task<ToolCommandOutput> RunAsync(ToolCommandRequest request, Action<string>? onOutputLine = null, CancellationToken ct = default)
        {
            var res = fn(request);
            if (!string.IsNullOrEmpty(res.StdOut)) onOutputLine?.Invoke(res.StdOut);
            return Task.FromResult(res);
        }
    }
}
