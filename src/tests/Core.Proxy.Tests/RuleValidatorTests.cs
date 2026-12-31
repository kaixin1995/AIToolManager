using Core.Proxy.Rules;
using Xunit;

namespace Core.Proxy.Tests;

public class RuleValidatorTests
{
    [Theory]
    [InlineData(@"\\Antigravity\\.*", true)]
    [InlineData(@"language_server(\.exe)?$", true)]
    [InlineData(@"(^|\\)agy(\.exe)?$", true)]
    [InlineData("node.exe", true)]
    [InlineData(@"[()]+", true)]
    [InlineData(@"C:\\Program Files \(x86\)\\[a-z(]+", true)]
    public void ValidatePattern_ValidPatterns(string pattern, bool expectedValid)
    {
        var result = RuleValidator.ValidatePattern(pattern);
        Assert.Equal(expectedValid, result.Valid);
    }

    [Fact]
    public void SingleRegexEscape_MatchesWindowsExePath()
    {
        var dir = @"D:\Code\AIToolManager\App";
        var pattern = "^" + System.Text.RegularExpressions.Regex.Escape(dir);
        Assert.True(RuleValidator.ValidatePattern(pattern).Valid);
        Assert.Matches(pattern, @"D:\Code\AIToolManager\App\AIToolManager.exe");
    }

    [Theory]
    [InlineData("(unclosed", "括号")]
    [InlineData("extra)", "括号")]
    [InlineData("[unclosed", "方括号")]
    [InlineData(@"\p{L}+", "Unicode")]
    public void ValidatePattern_InvalidPatterns(string pattern, string errorPart)
    {
        var result = RuleValidator.ValidatePattern(pattern);
        Assert.False(result.Valid);
        Assert.Contains(errorPart, result.Error);
    }

    [Fact]
    public void ValidateRuleSet_CollectsAllErrors()
    {
        var errors = RuleValidator.ValidateRuleSet("测试组",
            new List<string> { "(bad", "good.exe" },
            new List<string> { "also[bad" });
        Assert.Equal(2, errors.Count);
    }
}

public class BuiltinRulesTests
{
    [Fact]
    public void AntigravityRuleSet_ContainsCoreProcessPatterns()
    {
        var rules = Core.Common.Config.BuiltinRules.Antigravity;
        Assert.Contains(rules.Handle, h => h.Contains("Antigravity"));
        Assert.Contains(rules.Handle, h => h.Contains("language_server"));
        Assert.Contains(rules.Handle, h => h.Contains("agy"));
        Assert.True(rules.IsBuiltin);
        Assert.Equal(Core.Common.Config.BuiltinRules.AntigravityId, rules.Id);
    }
}

public class ProxyRuleComposerTests
{
    private static Core.Common.Discovery.ClientDiscoveryResult SampleDiscovery => new(
        Desktop: new Core.Common.Discovery.ClientTargetDiscovery(
            Core.Common.Discovery.ClientDetectionStatus.AutoDetected,
            @"C:\Users\me\AppData\Local\Programs\Antigravity\Antigravity.exe",
            new[] { @"C:\Users\me\AppData\Local\Programs\Antigravity\Antigravity.exe" },
            "已自动扫描发现"),
        Cli: new Core.Common.Discovery.ClientTargetDiscovery(
            Core.Common.Discovery.ClientDetectionStatus.AutoDetected,
            @"C:\Users\me\.local\bin\agy.exe",
            new[] { @"C:\Users\me\.local\bin\agy.exe" },
            "已自动扫描发现"));

    [Fact]
    public void Compose_DesktopOnly_ExcludesCliRules()
    {
        var cfg = new Core.Common.Config.AppConfig();
        Core.Common.Config.ProxyDefaults.EnsureBuiltinRuleSets(cfg);
        cfg.Proxy.Targets.ProxyDesktop = true;
        cfg.Proxy.Targets.ProxyCli = false;

        var composed = ProxyRuleComposer.Compose(cfg.Proxy, SampleDiscovery, @"D:\Apps\AIToolManager");

        Assert.Contains(composed.Handle, r => r.Source == "Desktop");
        Assert.DoesNotContain(composed.Handle, r => r.Source.Contains("CLI"));
        Assert.All(composed.Handle, r => Assert.True(RuleValidator.ValidatePattern(r.Pattern).Valid, r.Pattern));
        Assert.All(composed.Bypass, r => Assert.True(RuleValidator.ValidatePattern(r.Pattern).Valid, r.Pattern));
    }

    [Fact]
    public void Compose_CliOnly_ExcludesDesktopRulesAndProtectsSharedBinDir()
    {
        var cfg = new Core.Common.Config.AppConfig();
        Core.Common.Config.ProxyDefaults.EnsureBuiltinRuleSets(cfg);
        cfg.Proxy.Targets.ProxyDesktop = false;
        cfg.Proxy.Targets.ProxyCli = true;

        var composed = ProxyRuleComposer.Compose(cfg.Proxy, SampleDiscovery, @"D:\Apps\AIToolManager");

        Assert.DoesNotContain(composed.Handle, r => r.Source.Contains("Desktop"));
        var cliRule = Assert.Single(composed.Handle, r => r.Source == "CLI");
        // ~/.local/bin 是共享目录：只能精确匹配 agy.exe，绝不能匹配同目录其他工具
        Assert.Matches(cliRule.Pattern, @"C:\Users\me\.local\bin\agy.exe");
        Assert.Matches(cliRule.Pattern, @"\Device\HarddiskVolume3\Users\me\.local\bin\agy.exe");
        Assert.DoesNotMatch(cliRule.Pattern, @"C:\Users\me\.local\bin\other-tool.exe");
    }

    [Fact]
    public void BuildRuleForClientPath_DedicatedDesktopDir_MatchesSubprocessAndDevicePath()
    {
        var pattern = ProxyRuleComposer.BuildRuleForClientPath(
            @"D:\Portable\Antigravity Desktop\Antigravity.exe", isCli: false);

        Assert.True(RuleValidator.ValidatePattern(pattern).Valid);
        Assert.Matches(pattern, @"D:\Portable\Antigravity Desktop\Antigravity.exe");
        Assert.Matches(pattern, @"d:\Portable\Antigravity Desktop\resources\bin\language_server.exe");
        Assert.Matches(pattern, @"\Device\HarddiskVolume4\Portable\Antigravity Desktop\Antigravity.exe");
        Assert.DoesNotMatch(pattern, @"D:\Portable\OtherApp\app.exe");
    }

    [Fact]
    public void ClientDiscovery_ManualFileAndFolderResolution()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "agm-disc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            var exe = Path.Combine(tmp, "agy.exe");
            File.WriteAllBytes(exe, Array.Empty<byte>());

            // 填目录也能自动定位里面的 agy.exe
            var byDir = Core.Common.Discovery.ClientDiscoveryService.DiscoverCli(tmp);
            Assert.Equal(Core.Common.Discovery.ClientDetectionStatus.ManualValid, byDir.Status);
            Assert.Equal(exe, byDir.PrimaryPath, ignoreCase: true);

            // 填不存在的路径明确报 ManualMissing
            var missing = Core.Common.Discovery.ClientDiscoveryService.DiscoverCli(Path.Combine(tmp, "nope.exe"));
            Assert.Equal(Core.Common.Discovery.ClientDetectionStatus.ManualMissing, missing.Status);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void Compose_SelfExeBypass_ExactMatchAndDoesNotBypassSiblingClients()
    {
        var cfg = new Core.Common.Config.AppConfig();
        Core.Common.Config.ProxyDefaults.EnsureBuiltinRuleSets(cfg);
        cfg.Proxy.Targets.ProxyDesktop = true;
        cfg.Proxy.Targets.ProxyCli = true;

        var composed = ProxyRuleComposer.Compose(
            cfg.Proxy, SampleDiscovery, @"D:\SharedTools\AIToolManager.exe");

        var selfBypass = Assert.Single(composed.Bypass, r => r.Source == "防回环");
        Assert.True(RuleValidator.ValidatePattern(selfBypass.Pattern).Valid);
        Assert.Matches(selfBypass.Pattern, @"D:\SharedTools\AIToolManager.exe");
        Assert.Matches(selfBypass.Pattern, @"\Device\HarddiskVolume2\SharedTools\AIToolManager.exe");
        // 同目录下的其他客户端绝不能被防回环规则误绕过
        Assert.DoesNotMatch(selfBypass.Pattern, @"D:\SharedTools\Antigravity.exe");
        Assert.DoesNotMatch(selfBypass.Pattern, @"D:\SharedTools\agy.exe");
    }

    [Fact]
    public void Compose_BothTargetsDisabled_NoClientHandlesAreForced()
    {
        var cfg = new Core.Common.Config.AppConfig();
        Core.Common.Config.ProxyDefaults.EnsureBuiltinRuleSets(cfg);
        cfg.Proxy.Targets.ProxyDesktop = false;
        cfg.Proxy.Targets.ProxyCli = false;

        var composed = ProxyRuleComposer.Compose(
            cfg.Proxy, SampleDiscovery, @"D:\Apps\AIToolManager.exe");

        Assert.Empty(composed.Handle);
        Assert.Contains(composed.Bypass, r => r.Source == "防回环");
    }

    [Fact]
    public void DiscoverInstalledClients_DistinguishesClassicVsIdeAndRequiresActualExecutable()
    {
        Assert.False(Core.Common.Discovery.ClientDiscoveryService.IsIdePath(@"C:\Users\me\AppData\Local\Programs\antigravity\Antigravity.exe"));
        Assert.True(Core.Common.Discovery.ClientDiscoveryService.IsIdePath(@"C:\Users\me\AppData\Local\Programs\Antigravity IDE\Antigravity IDE.exe"));
        Assert.True(Core.Common.Discovery.ClientDiscoveryService.IsIdePath(@"D:\Apps\antigravity-ide\antigravity-ide.exe"));

        var tmp = Path.Combine(Path.GetTempPath(), "agm-inst-" + Guid.NewGuid().ToString("N"));
        var classicDir = Path.Combine(tmp, "Classic");
        var emptyIdeDir = Path.Combine(tmp, "EmptyIde");
        Directory.CreateDirectory(classicDir);
        Directory.CreateDirectory(emptyIdeDir);
        try
        {
            var classicExe = Path.Combine(classicDir, "Antigravity.exe");
            File.WriteAllBytes(classicExe, Array.Empty<byte>());

            var cfg = new Core.Common.Config.AppConfig();
            cfg.Paths.ClassicExecutable = classicExe;
            cfg.Paths.IdeExecutable = emptyIdeDir; // 仅空目录无可执行文件，绝不能判定为已安装
            cfg.Paths.CliExecutable = Path.Combine(tmp, "missing-agy.exe");

            var discovered = Core.Common.Discovery.ClientDiscoveryService.DiscoverInstalledClients(cfg);
            Assert.True(discovered.Classic.IsFound);
            Assert.Equal(classicExe, discovered.Classic.PrimaryPath, ignoreCase: true);
            Assert.False(discovered.Ide.IsFound);
            Assert.False(discovered.Cli.IsFound);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void Compose_CodexEnabled_GeneratesValidAndAccurateRules()
    {
        var cfg = new Core.Common.Config.AppConfig();
        Core.Common.Config.ProxyDefaults.EnsureBuiltinRuleSets(cfg);
        cfg.Proxy.Targets.ProxyDesktop = false;
        cfg.Proxy.Targets.ProxyCli = false;
        cfg.Proxy.Targets.ProxyCodexDesktop = true;
        cfg.Proxy.Targets.ProxyCodexCli = true;

        var discovery = new Core.Common.Discovery.ClientDiscoveryResult(
            Desktop: Core.Common.Discovery.ClientTargetDiscovery.Empty(),
            Cli: Core.Common.Discovery.ClientTargetDiscovery.Empty(),
            CodexDesktop: new Core.Common.Discovery.ClientTargetDiscovery(
                Core.Common.Discovery.ClientDetectionStatus.AutoDetected,
                @"C:\Program Files\WindowsApps\OpenAI.Codex_1.0.42.0_x64__abc123\app\Codex.exe",
                new[] { @"C:\Program Files\WindowsApps\OpenAI.Codex_1.0.42.0_x64__abc123\app\Codex.exe" },
                "已自动扫描发现"),
            CodexCli: new Core.Common.Discovery.ClientTargetDiscovery(
                Core.Common.Discovery.ClientDetectionStatus.AutoDetected,
                @"C:\Users\me\AppData\Roaming\npm\node_modules\@openai\codex\vendor\x86_64-pc-windows-msvc\codex\codex.exe",
                new[] { @"C:\Users\me\AppData\Roaming\npm\node_modules\@openai\codex\vendor\x86_64-pc-windows-msvc\codex\codex.exe" },
                "已自动发现原生二进制"));

        var composed = ProxyRuleComposer.Compose(cfg.Proxy, discovery, @"D:\Apps\AIToolManager.exe");

        Assert.All(composed.Handle, r => Assert.True(RuleValidator.ValidatePattern(r.Pattern).Valid, r.Pattern));
        Assert.All(composed.Bypass, r => Assert.True(RuleValidator.ValidatePattern(r.Pattern).Valid, r.Pattern));

        Assert.Contains(composed.Handle, r => r.Source == "Codex Desktop");
        Assert.Contains(composed.Handle, r => r.Source == "Codex CLI");

        // Codex Desktop MSIX 兜底正则跨版本哈希升级依然生效
        Assert.Matches(ProxyRuleComposer.CodexDesktopFallbackMsixPattern,
            @"\Device\HarddiskVolume3\Program Files\WindowsApps\OpenAI.Codex_2.9.99.0_x64__newHash\app\ChatGPT.exe");

        // Codex Desktop 后台 Rust API/WebSocket 引擎位于 %LOCALAPPDATA%\OpenAI\Codex\bin\<hash>\codex.exe 及 runtimes，必须 100% 命中
        Assert.Matches(ProxyRuleComposer.CodexDesktopFallbackDirPattern,
            @"C:\Users\me\AppData\Local\OpenAI\Codex\bin\61932a3e1699bb65\codex.exe");
        Assert.Matches(ProxyRuleComposer.CodexDesktopFallbackDirPattern,
            @"\Device\HarddiskVolume3\Users\me\AppData\Local\OpenAI\Codex\bin\61932a3e1699bb65\codex.exe");
        Assert.Matches(ProxyRuleComposer.CodexDesktopFallbackDirPattern,
            @"C:\Users\me\AppData\Local\OpenAI\Codex\runtimes\cua_node\768bc4e7dd468fe4\bin\node_repl.exe");
        Assert.Matches(ProxyRuleComposer.CodexDesktopFallbackDirPattern,
            @"C:\Users\me\.cache\codex-runtimes\codex-primary-runtime\dependencies\node\bin\node.exe");
        Assert.DoesNotMatch(ProxyRuleComposer.CodexDesktopFallbackDirPattern,
            @"C:\Program Files\nodejs\node.exe");

        // Codex CLI 兜底正则同样覆盖 OpenAI\Codex\bin\<hash>\codex.exe
        Assert.Matches(ProxyRuleComposer.CodexCliFallbackPathPattern,
            @"C:\Users\me\AppData\Local\OpenAI\Codex\bin\61932a3e1699bb65\codex.exe");

        // Codex CLI 精确命中 npm vendor 里的原生 codex.exe，绝不拦截 node.exe
        var codexCliRule = Assert.Single(composed.Handle, r => r.Source == "Codex CLI");
        Assert.Matches(codexCliRule.Pattern,
            @"C:\Users\me\AppData\Roaming\npm\node_modules\@openai\codex\vendor\x86_64-pc-windows-msvc\codex\codex.exe");
        Assert.DoesNotMatch(codexCliRule.Pattern, @"C:\Program Files\nodejs\node.exe");
    }

    [Fact]
    public void Compose_CodexCliOnly_SkipsNpmCmdAndDoesNotInterceptCodexDesktop()
    {
        var cfg = new Core.Common.Config.AppConfig();
        Core.Common.Config.ProxyDefaults.EnsureBuiltinRuleSets(cfg);
        cfg.Proxy.Targets.ProxyDesktop = false;
        cfg.Proxy.Targets.ProxyCli = false;
        cfg.Proxy.Targets.ProxyCodexDesktop = false;
        cfg.Proxy.Targets.ProxyCodexCli = true;

        var discovery = new Core.Common.Discovery.ClientDiscoveryResult(
            Desktop: Core.Common.Discovery.ClientTargetDiscovery.Empty(),
            Cli: Core.Common.Discovery.ClientTargetDiscovery.Empty(),
            CodexCli: new Core.Common.Discovery.ClientTargetDiscovery(
                Core.Common.Discovery.ClientDetectionStatus.AutoDetected,
                @"C:\Users\me\AppData\Roaming\npm\codex.cmd",
                new[] { @"C:\Users\me\AppData\Roaming\npm\codex.cmd" },
                "检测到 npm 脚本版",
                IsNpmWrapperOnly: true));

        var composed = ProxyRuleComposer.Compose(cfg.Proxy, discovery, @"D:\Apps\AIToolManager.exe");

        // 绝不能为 .cmd 或 node.exe 生成拦截规则
        Assert.DoesNotContain(composed.Handle, r => r.Pattern.Contains("codex\\.cmd", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(composed.Handle, r => r.Pattern.Contains("node", StringComparison.OrdinalIgnoreCase));
        // 仅开启 Codex CLI 时，兜底规则命中 .cargo\bin\codex.exe 但绝不误伤 Codex Desktop MSIX
        Assert.Contains(composed.Handle, r => System.Text.RegularExpressions.Regex.IsMatch(
            @"C:\Users\me\.cargo\bin\codex.exe", r.Pattern));
        Assert.DoesNotContain(composed.Handle, r => System.Text.RegularExpressions.Regex.IsMatch(
            @"C:\Program Files\WindowsApps\OpenAI.Codex_1.0.0_x64__abc\app\Codex.exe", r.Pattern));
    }

    [Fact]
    public void ClientDiscovery_ResolvesCodexNativeBinaryInsideNpmAndDistinguishesPaths()
    {
        Assert.True(Core.Common.Discovery.ClientDiscoveryService.IsCodexDesktopPath(@"C:\Program Files\WindowsApps\OpenAI.Codex_1.0.0_x64__abc\app\ChatGPT.exe"));
        Assert.True(Core.Common.Discovery.ClientDiscoveryService.IsCodexDesktopPath(@"C:\Program Files\WindowsApps\OpenAI.Codex_1.0.0_x64__abc\app\Codex.exe"));
        Assert.True(Core.Common.Discovery.ClientDiscoveryService.IsCodexDesktopPath(@"C:\Users\me\AppData\Local\OpenAI\Codex\bin\61932a3e1699bb65\codex.exe"));
        Assert.False(Core.Common.Discovery.ClientDiscoveryService.IsCodexDesktopPath(@"C:\Users\me\.cargo\bin\codex.exe"));
        Assert.False(Core.Common.Discovery.ClientDiscoveryService.IsCodexDesktopPath(@"C:\Users\me\AppData\Roaming\npm\node_modules\@openai\codex\vendor\x86_64-pc-windows-msvc\codex\codex.exe"));
        Assert.True(Core.Common.Discovery.ClientDiscoveryService.IsScriptOrNodeWrapperPath(@"C:\Users\me\AppData\Roaming\npm\codex.cmd"));
        Assert.True(Core.Common.Discovery.ClientDiscoveryService.IsScriptOrNodeWrapperPath(@"C:\Program Files\nodejs\node.exe"));
        Assert.False(Core.Common.Discovery.ClientDiscoveryService.IsScriptOrNodeWrapperPath(@"C:\Users\me\.cargo\bin\codex.exe"));

        var tmp = Path.Combine(Path.GetTempPath(), "agm-codex-npm-" + Guid.NewGuid().ToString("N"));
        var nativeDir = Path.Combine(tmp, "node_modules", "@openai", "codex", "vendor", "x86_64-pc-windows-msvc", "codex");
        Directory.CreateDirectory(nativeDir);
        try
        {
            var nativeExe = Path.Combine(nativeDir, "codex.exe");
            var cmdShim = Path.Combine(tmp, "codex.cmd");
            File.WriteAllBytes(nativeExe, Array.Empty<byte>());
            File.WriteAllText(cmdShim, "@echo off");

            var discovered = Core.Common.Discovery.ClientDiscoveryService.DiscoverCodexCli(cmdShim);
            Assert.Equal(Core.Common.Discovery.ClientDetectionStatus.ManualValid, discovered.Status);
            Assert.False(discovered.IsNpmWrapperOnly);
            Assert.Equal(nativeExe, discovered.PrimaryPath, ignoreCase: true);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void Compose_UpstreamProxyCoreBypass_AlwaysPresentAndAccurate()
    {
        var cfg = new Core.Common.Config.AppConfig();
        Core.Common.Config.ProxyDefaults.EnsureBuiltinRuleSets(cfg);
        cfg.Proxy.Targets.ProxyDesktop = true;
        cfg.Proxy.Targets.ProxyCodexDesktop = true;

        var composed = ProxyRuleComposer.Compose(
            cfg.Proxy, SampleDiscovery, @"D:\Apps\AIToolManager.exe");

        var upstreamBypass = Assert.Single(composed.Bypass, r => r.Source == "上游代理防回环");
        Assert.True(RuleValidator.ValidatePattern(upstreamBypass.Pattern, isBypass: true).Valid);

        // 常见本地代理内核与虚拟组网守护进程必须全部放行，杜绝 FilterDns 劫持引发 DNS 死锁
        var mustMatch = new[]
        {
            @"D:\Tool\v2rayN\bin\xray\xray.exe",
            @"\Device\HarddiskVolume4\Tool\v2rayN\bin\xray\xray.exe",
            @"D:\Tool\v2rayN\v2rayN.exe",
            @"C:\Tools\sing-box\sing-box.exe",
            @"C:\Program Files\Clash Verge\verge-mihomo.exe",
            @"C:\Tools\mihomo-windows-amd64.exe",
            @"C:\Tools\clash-verge.exe",
            @"C:\Tools\FlClashCore.exe",
            @"C:\Tools\easytier-core.exe",
            @"C:\Program Files\Tailscale\tailscaled.exe",
        };
        foreach (var path in mustMatch)
            Assert.Matches(upstreamBypass.Pattern, path);

        // AI 目标客户端进程绝不能被误放行
        var mustNotMatch = new[]
        {
            @"C:\Users\me\AppData\Local\Programs\Antigravity\Antigravity.exe",
            @"C:\Users\me\.local\bin\agy.exe",
            @"C:\Program Files\WindowsApps\OpenAI.Codex_1.0.42.0_x64__abc\app\ChatGPT.exe",
            @"C:\Users\me\AppData\Local\OpenAI\Codex\bin\61932a3e1699bb65\codex.exe",
            @"C:\Users\me\AppData\Local\Programs\Antigravity\resources\app\extensions\antigravity\bin\language_server_windows_x64.exe",
        };
        foreach (var path in mustNotMatch)
            Assert.DoesNotMatch(upstreamBypass.Pattern, path);
    }

    [Fact]
    public void ClientDiscovery_ResolvesMsixAppExecutionAlias_ForCodexDesktop()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "agm-msix-alias-" + Guid.NewGuid().ToString("N"));
        var pkgRoot = Path.Combine(tmp, "ProgramFiles", "WindowsApps", "OpenAI.Codex_26.1218.14179.0_x64__2p2nqsd0c76g0");
        var appDir = Path.Combine(pkgRoot, "app");
        var winAppsOverride = Path.Combine(tmp, "LocalWindowsApps");
        var scopedAliasDir = Path.Combine(winAppsOverride, "OpenAI.Codex_2p2nqsd0c76g0");
        Directory.CreateDirectory(appDir);
        Directory.CreateDirectory(scopedAliasDir);
        try
        {
            var exePath = Path.Combine(appDir, "ChatGPT.exe");
            var aliasPath = Path.Combine(scopedAliasDir, "chatgpt-desktop.exe");
            File.WriteAllBytes(exePath, Array.Empty<byte>());
            File.WriteAllBytes(aliasPath, Array.Empty<byte>());
            File.WriteAllText(Path.Combine(pkgRoot, "AppxManifest.xml"), """
                <?xml version="1.0" encoding="utf-8"?>
                <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                         xmlns:uap3="http://schemas.microsoft.com/appx/manifest/uap/windows10/3"
                         xmlns:desktop="http://schemas.microsoft.com/appx/manifest/desktop/windows10">
                  <Applications>
                    <Application Id="App" Executable="app/ChatGPT.exe" EntryPoint="Windows.FullTrustApplication">
                      <Extensions>
                        <uap3:Extension Category="windows.appExecutionAlias">
                          <uap3:AppExecutionAlias>
                            <desktop:ExecutionAlias Alias="chatgpt-desktop.exe" />
                          </uap3:AppExecutionAlias>
                        </uap3:Extension>
                      </Extensions>
                    </Application>
                  </Applications>
                </Package>
                """);

            var aumid = Core.Common.Discovery.ClientDiscoveryService.TryResolveMsixAppUserModelId(exePath);
            Assert.Equal("OpenAI.Codex_2p2nqsd0c76g0!App", aumid);

            var resolvedAlias = Core.Common.Discovery.ClientDiscoveryService.TryResolveMsixAppExecutionAlias(exePath, winAppsOverride);
            Assert.Equal(aliasPath, resolvedAlias, ignoreCase: true);

            // 删除分包目录别名后，应平滑回退到 WindowsApps 根目录别名
            File.Delete(aliasPath);
            var rootAliasPath = Path.Combine(winAppsOverride, "chatgpt-desktop.exe");
            File.WriteAllBytes(rootAliasPath, Array.Empty<byte>());
            var fallbackAlias = Core.Common.Discovery.ClientDiscoveryService.TryResolveMsixAppExecutionAlias(exePath, winAppsOverride);
            Assert.Equal(rootAliasPath, fallbackAlias, ignoreCase: true);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void ProxyTargetsConfig_LegacyJsonDeserialization_PreservesDefaults()
    {
        const string legacyJson = """{"ProxyDesktop":true,"ProxyCli":false}""";
        var parsed = System.Text.Json.JsonSerializer.Deserialize<Core.Common.Config.ProxyTargetsConfig>(legacyJson)!;
        Assert.True(parsed.ProxyDesktop);
        Assert.False(parsed.ProxyCli);
        Assert.False(parsed.ProxyCodexDesktop);
        Assert.False(parsed.ProxyCodexCli);
        Assert.Equal(1, parsed.CountEnabled());
    }
}
