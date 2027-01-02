using System.IO.Compression;
using System.Net;
using System.Text;
using Core.Common.Config;
using Core.Common.Discovery;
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

        // SemVer 2.0 预发布数值比较：rc.2 < rc.10 < 正式版
        Assert.True(AiToolVersionParser.IsUpdateAvailable("0.4.0-rc.1", "0.4.0-rc.2"));
        Assert.True(AiToolVersionParser.IsUpdateAvailable("0.4.0-rc.2", "0.4.0-rc.10"));
        Assert.False(AiToolVersionParser.IsUpdateAvailable("0.4.0-rc.10", "0.4.0-rc.2"));
        Assert.True(AiToolVersionParser.IsUpdateAvailable("0.4.0-rc.10", "0.4.0"));
        Assert.True(AiToolVersionParser.IsUpdateAvailable("0.2.2-rc.5", "0.2.2-rc.12"));
        Assert.True(AiToolVersionParser.IsUpdateAvailable("0.2.2-rc.12", "0.2.2"));
    }

    [Fact]
    public void VersionParser_ParsesElectronUpdaterYaml()
    {
        const string yaml = """
            version: 0.4.0-rc.2
            files:
              - url: DeepSeek-Harness-Setup-0.4.0-rc.2.exe
                sha512: abc
            path: 'DeepSeek-Harness-Setup-0.4.0-rc.2.exe'
            releaseDate: '2027-01-02T08:00:00.000Z'
            """;
        var (ver, path, date) = AiToolVersionParser.ParseElectronUpdaterYaml(yaml);
        Assert.Equal("0.4.0-rc.2", ver);
        Assert.Equal("DeepSeek-Harness-Setup-0.4.0-rc.2.exe", path);
        Assert.Equal("2027-01-02T08:00:00.000Z", date);

        const string yamlNoPath = """
            version: '0.5.0'
            files:
              - url: dsh-setup-0.5.0.exe
            """;
        var (ver2, path2, date2) = AiToolVersionParser.ParseElectronUpdaterYaml(yamlNoPath);
        Assert.Equal("0.5.0", ver2);
        Assert.Equal("dsh-setup-0.5.0.exe", path2);
        Assert.Null(date2);
    }

    [Fact]
    public void Catalog_ContainsDeepSeekHarnessAndRemovesConflictingCodexWingetId()
    {
        var codexCli = Assert.Single(AiToolCatalog.All, d => d.Id == "codex-cli");
        Assert.Equal(AiToolInstallMethod.CodexCliInstaller, codexCli.InstallMethod);
        Assert.Null(codexCli.WingetId);
        Assert.True(codexCli.SupportsSilentCliUpgrade);

        var dsDesktop = Assert.Single(AiToolCatalog.All, d => d.Id == "deepseek-harness-desktop");
        Assert.Equal(AiToolCategory.CompanionDesktop, dsDesktop.Category);
        Assert.Equal(AiToolInstallMethod.DeepSeekHarnessDesktopDownloader, dsDesktop.InstallMethod);

        var dsCli = Assert.Single(AiToolCatalog.All, d => d.Id == "deepseek-harness-cli");
        Assert.Equal(AiToolCategory.CompanionCli, dsCli.Category);
        Assert.Equal("@deepseek-ai/dsh", dsCli.NpmPackageName);
        Assert.Equal("dsh", dsCli.CliCommandName);
        Assert.True(dsCli.SupportsSilentCliUpgrade);

        var claude = Assert.Single(AiToolCatalog.All, d => d.Id == "claude-code");
        Assert.Equal(AiToolInstallMethod.ClaudeCodeInstaller, claude.InstallMethod);
        Assert.True(claude.SupportsSilentCliUpgrade);

        var opencode = Assert.Single(AiToolCatalog.All, d => d.Id == "opencode-cli");
        Assert.Equal(AiToolInstallMethod.OpenCodeCliInstaller, opencode.InstallMethod);
        Assert.Equal("anomalyco.opencode", opencode.WingetId);
        Assert.True(opencode.SupportsSilentCliUpgrade);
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

    [Fact]
    public async Task CodexCli_InstallsStandaloneNativeZipFromGitHub_WhenNpmMissing_NeverCallsWinget()
    {
        var cfg = new AppConfig();
        string tempBinRoot = Path.Combine(Path.GetTempPath(), $"aitool-codex-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempBinRoot);
        try
        {
            byte[] zipBytes;
            using (var ms = new MemoryStream())
            {
                using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var entry = archive.CreateEntry("codex-x86_64-pc-windows-msvc.exe");
                    using var es = entry.Open();
                    es.Write(Encoding.ASCII.GetBytes("STUB_CODEX_EXE"));
                }
                zipBytes = ms.ToArray();
            }

            var recordedCmds = new List<ToolCommandRequest>();
            var addedPathDirs = new List<string>();
            var handler = new StubHttpHandler(req =>
            {
                string url = req.RequestUri!.ToString();
                if (url.Contains("api.github.com/repos/openai/codex/releases/latest"))
                {
                    return JsonResp("""
                        {
                          "tag_name": "rust-v0.180.0",
                          "assets": [
                            {
                              "name": "codex-x86_64-pc-windows-msvc.exe.zip",
                              "browser_download_url": "https://example.test/codex-x86_64-pc-windows-msvc.exe.zip"
                            }
                          ]
                        }
                        """);
                }
                if (url == "https://example.test/codex-x86_64-pc-windows-msvc.exe.zip")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
                }
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            });

            var catalog = new[] { AiToolCatalog.All.First(d => d.Id == "codex-cli") };
            using var svc = new AiToolUpdateService(
                () => cfg,
                () => { },
                () => new HttpClient(handler),
                () => "http://127.0.0.1:27890",
                () => "1.0.0.21",
                new StubRunner(req => { recordedCmds.Add(req); return new ToolCommandOutput(0, "codex-cli 0.180.0", "", false); }),
                catalog: catalog,
                commandResolver: _ => null,
                nativeBinInstallRoot: tempBinRoot,
                addToUserPathHandler: d => addedPathDirs.Add(d));

            var res = await svc.InstallOrUpgradeAsync("codex-cli");
            Assert.True(res.Success, res.Summary + "\n" + res.OutputLog);

            string installedExe = Path.Combine(tempBinRoot, "codex", "codex.exe");
            Assert.True(File.Exists(installedExe));
            Assert.Equal("STUB_CODEX_EXE", File.ReadAllText(installedExe));
            Assert.Contains(Path.Combine(tempBinRoot, "codex"), addedPathDirs);
            Assert.DoesNotContain(recordedCmds, r => r.FileName.Contains("winget", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            try { Directory.Delete(tempBinRoot, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ClaudeCode_UsesNativePs1Installer_WhenNpmMissing()
    {
        var cfg = new AppConfig();
        var recordedCmds = new List<ToolCommandRequest>();
        var handler = new StubHttpHandler(req =>
        {
            if (req.RequestUri!.ToString().Contains("claude.ai/install.ps1"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("Write-Host 'claude stub'", Encoding.UTF8, "text/plain") };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var catalog = new[] { AiToolCatalog.All.First(d => d.Id == "claude-code") };
        using var svc = new AiToolUpdateService(
            () => cfg,
            () => { },
            () => new HttpClient(handler),
            () => "http://127.0.0.1:27890",
            () => "1.0.0.21",
            new StubRunner(req => { recordedCmds.Add(req); return new ToolCommandOutput(0, "ok", "", false); }),
            catalog: catalog,
            commandResolver: _ => null);

        var res = await svc.InstallOrUpgradeAsync("claude-code");
        Assert.True(res.Success);
        var ps = Assert.Single(recordedCmds, r => r.FileName == "powershell.exe");
        Assert.Contains("-File", ps.Arguments);
        Assert.Equal("http://127.0.0.1:27890", ps.EnvironmentVariables["HTTPS_PROXY"]);
    }

    [Fact]
    public async Task DeepSeekHarnessDesktop_ChecksElectronUpdaterFeedAndDownloadsInstaller()
    {
        var cfg = new AppConfig();
        string? launchedPath = null;
        var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url == "https://download.deepseek.com/dsh-desk/feeds/win-x64/stable.yml")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""
                        version: 0.4.0-rc.2
                        path: DeepSeek-Harness-Setup-0.4.0-rc.2.exe
                        releaseDate: '2027-01-02T08:00:00.000Z'
                        """, Encoding.UTF8, "text/yaml"),
                };
            }
            if (url == "https://download.deepseek.com/dsh-desk/feeds/win-x64/DeepSeek-Harness-Setup-0.4.0-rc.2.exe")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.ASCII.GetBytes("DSH_SETUP")) };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var catalog = new[] { AiToolCatalog.All.First(d => d.Id == "deepseek-harness-desktop") };
        using var svc = new AiToolUpdateService(
            () => cfg,
            () => { },
            () => new HttpClient(handler),
            () => null,
            () => "1.0.0.21",
            launchInstallerHandler: p => launchedPath = p,
            catalog: catalog);

        var snapshots = await svc.CheckAllAsync();
        var ds = Assert.Single(snapshots);
        Assert.Equal("0.4.0-rc.2", ds.LatestVersion);
        Assert.Equal("https://download.deepseek.com/dsh-desk/feeds/win-x64/DeepSeek-Harness-Setup-0.4.0-rc.2.exe", ds.DownloadUrl);
        Assert.Null(ds.CheckError);

        var res = await svc.InstallOrUpgradeAsync("deepseek-harness-desktop");
        Assert.True(res.Success);
        Assert.True(res.OpenedExternalPage);
        Assert.NotNull(launchedPath);
        Assert.True(File.Exists(launchedPath!));
        try { File.Delete(launchedPath!); } catch { }
    }

    [Fact]
    public async Task DeepSeekHarnessDesktop_FallsBackToGitHubPreRelease_WhenFeedUnavailable()
    {
        var cfg = new AppConfig();
        var handler = new StubHttpHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("api.github.com/repos/deepseek-ai/deepseek-harness/releases"))
            {
                return JsonResp("""
                    [
                      {
                        "tag_name": "v0.4.0-rc.3",
                        "draft": false,
                        "prerelease": true,
                        "html_url": "https://github.com/deepseek-ai/deepseek-harness/releases/tag/v0.4.0-rc.3",
                        "published_at": "2027-01-02T09:00:00Z",
                        "assets": [
                          {
                            "name": "DeepSeek-Harness-0.4.0-rc.3-win-x64-setup.exe",
                            "browser_download_url": "https://github.com/deepseek-ai/deepseek-harness/releases/download/v0.4.0-rc.3/DeepSeek-Harness-0.4.0-rc.3-win-x64-setup.exe"
                          }
                        ]
                      }
                    ]
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var catalog = new[] { AiToolCatalog.All.First(d => d.Id == "deepseek-harness-desktop") };
        using var svc = new AiToolUpdateService(
            () => cfg,
            () => { },
            () => new HttpClient(handler),
            () => null,
            () => "1.0.0.21",
            catalog: catalog);

        var snapshots = await svc.CheckAllAsync();
        var ds = Assert.Single(snapshots);
        Assert.Equal("0.4.0-rc.3", ds.LatestVersion);
        Assert.Equal(
            "https://github.com/deepseek-ai/deepseek-harness/releases/download/v0.4.0-rc.3/DeepSeek-Harness-0.4.0-rc.3-win-x64-setup.exe",
            ds.DownloadUrl);
        Assert.Null(ds.CheckError);
    }

    [Fact]
    public void ClientDiscoveryService_IncludesOfficialAgyBinAndLivePathDirectories()
    {
        var dirs = ClientDiscoveryService.GetCliSearchDirectories(
            home: @"C:\Users\demo",
            localAppData: @"C:\Users\demo\AppData\Local",
            appData: @"C:\Users\demo\AppData\Roaming",
            programFiles: @"C:\Program Files");

        Assert.Contains(@"C:\Users\demo\AppData\Local\agy\bin", dirs);
        Assert.Contains(@"C:\Users\demo\AppData\Local\agy", dirs);

        var livePath = ClientDiscoveryService.EnumerateLivePathDirectories();
        Assert.NotEmpty(livePath);
        Assert.DoesNotContain(livePath, d => d.Contains('"'));
        Assert.Equal(livePath.Count, livePath.Distinct(StringComparer.OrdinalIgnoreCase).Count());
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
