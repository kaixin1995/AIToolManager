using System.Diagnostics;
using System.Text;

namespace Core.Common.Tools;

public enum AiToolCategory
{
    CoreClient,
    CompanionDesktop,
    CompanionCli,
    SelfApp,
}

public enum AiToolInstallMethod
{
    AntigravityDesktopDownloader,
    AgyCliInstallerOrUpdater,
    CodexCliInstaller,
    ClaudeCodeInstaller,
    OpenCodeCliInstaller,
    DeepSeekHarnessDesktopDownloader,
    NpmGlobalOrWinget,
    MsixStoreOrOfficial,
    GitHubSelfRelease,
}

public sealed record AiToolDefinition(
    string Id,
    string DisplayName,
    AiToolCategory Category,
    string Description,
    AiToolInstallMethod InstallMethod,
    string? NpmPackageName = null,
    string? WingetId = null,
    string? AntigravityReleaseKey = null,
    string? CliCommandName = null,
    string OfficialDownloadUrl = "",
    string ChangelogUrl = "")
{
    public bool SupportsSilentCliUpgrade => InstallMethod is
        AiToolInstallMethod.AgyCliInstallerOrUpdater
        or AiToolInstallMethod.CodexCliInstaller
        or AiToolInstallMethod.ClaudeCodeInstaller
        or AiToolInstallMethod.OpenCodeCliInstaller
        or AiToolInstallMethod.NpmGlobalOrWinget;
}

public sealed record AiToolStatusSnapshot(
    string Id,
    AiToolDefinition Definition,
    bool IsInstalled,
    string? InstalledPath,
    string? LocalVersion,
    string? LatestVersion,
    string? LatestReleaseDate,
    string? ReleaseUrl,
    string? DownloadUrl,
    bool UpdateAvailable,
    string InstallSource,
    string? CheckError,
    DateTimeOffset CheckedAtUtc);

public sealed record AiToolActionResult(
    bool Success,
    string Summary,
    string OutputLog,
    bool OpenedExternalPage = false);

public sealed record ToolCommandRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory,
    IReadOnlyDictionary<string, string> EnvironmentVariables,
    int TimeoutSeconds = 300,
    IReadOnlyList<string>? EnvKeysToRemove = null);

public sealed record ToolCommandOutput(
    int ExitCode,
    string StdOut,
    string StdErr,
    bool TimedOut);

public interface IToolCommandRunner
{
    Task<ToolCommandOutput> RunAsync(
        ToolCommandRequest request,
        Action<string>? onOutputLine = null,
        CancellationToken ct = default);
}

/// <summary>默认外部命令执行器：无窗口启动、实时行流式输出、超时整树终止。</summary>
public sealed class ProcessToolCommandRunner : IToolCommandRunner
{
    public async Task<ToolCommandOutput> RunAsync(
        ToolCommandRequest request,
        Action<string>? onOutputLine = null,
        CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo
        {
            FileName = request.FileName,
            WorkingDirectory = !string.IsNullOrWhiteSpace(request.WorkingDirectory) && Directory.Exists(request.WorkingDirectory)
                ? request.WorkingDirectory
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var arg in request.Arguments)
            psi.ArgumentList.Add(arg);

        if (request.EnvKeysToRemove is not null)
        {
            foreach (var key in request.EnvKeysToRemove)
                psi.Environment.Remove(key);
        }

        foreach (var (k, v) in request.EnvironmentVariables)
            psi.Environment[k] = v;

        var stdoutBuf = new StringBuilder();
        var stderrBuf = new StringBuilder();
        var outGate = new object();

        using var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (outGate) stdoutBuf.AppendLine(e.Data);
            onOutputLine?.Invoke(e.Data);
        };
        proc.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is null) return;
            lock (outGate) stderrBuf.AppendLine(e.Data);
            onOutputLine?.Invoke(e.Data);
        };

        if (!proc.Start())
            return new ToolCommandOutput(-1, "", $"无法启动进程：{request.FileName}", false);

        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSeconds, 10, 900)));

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

        // 等待异步输出回调冲刷完毕
        try { proc.WaitForExit(1500); } catch { }

        string stdout, stderr;
        lock (outGate)
        {
            stdout = stdoutBuf.ToString().Trim();
            stderr = stderrBuf.ToString().Trim();
        }
        return new ToolCommandOutput(timedOut ? -1 : proc.ExitCode, stdout, stderr, timedOut);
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

public static class AiToolCatalog
{
    public static readonly IReadOnlyList<AiToolDefinition> All = new[]
    {
        new AiToolDefinition(
            Id: "antigravity-desktop",
            DisplayName: "Antigravity Desktop",
            Category: AiToolCategory.CoreClient,
            Description: "Google Antigravity 桌面主程序",
            InstallMethod: AiToolInstallMethod.AntigravityDesktopDownloader,
            AntigravityReleaseKey: "hub",
            OfficialDownloadUrl: "https://antigravity.google/download",
            ChangelogUrl: "https://antigravity.google/docs/changelog/?tab=app"),

        new AiToolDefinition(
            Id: "agy-cli",
            DisplayName: "Antigravity CLI (agy)",
            Category: AiToolCategory.CoreClient,
            Description: "官方终端命令行工具（定时唤醒与独立会话依赖）",
            InstallMethod: AiToolInstallMethod.AgyCliInstallerOrUpdater,
            AntigravityReleaseKey: "cli",
            CliCommandName: "agy",
            OfficialDownloadUrl: "https://antigravity.google/docs/getting-started/?tab=cli",
            ChangelogUrl: "https://antigravity.google/docs/changelog/?tab=cli"),

        new AiToolDefinition(
            Id: "codex-cli",
            DisplayName: "Codex CLI",
            Category: AiToolCategory.CoreClient,
            Description: "OpenAI Codex 官方终端 CLI（npm / GitHub 原生二进制，免 Node.js 也可安装）",
            InstallMethod: AiToolInstallMethod.CodexCliInstaller,
            NpmPackageName: "@openai/codex",
            WingetId: null,
            CliCommandName: "codex",
            OfficialDownloadUrl: "https://github.com/openai/codex",
            ChangelogUrl: "https://github.com/openai/codex/releases"),

        new AiToolDefinition(
            Id: "codex-desktop",
            DisplayName: "Codex Desktop",
            Category: AiToolCategory.CoreClient,
            Description: "OpenAI Codex / ChatGPT 桌面版（MSIX / 商店托管）",
            InstallMethod: AiToolInstallMethod.MsixStoreOrOfficial,
            OfficialDownloadUrl: "https://openai.com/codex",
            ChangelogUrl: "https://openai.com/codex"),

        new AiToolDefinition(
            Id: "deepseek-harness-desktop",
            DisplayName: "DeepSeek Harness",
            Category: AiToolCategory.CompanionDesktop,
            Description: "DeepSeek 官方开源 Agent 桌面端（支持自动检测新版并下载官方安装包）",
            InstallMethod: AiToolInstallMethod.DeepSeekHarnessDesktopDownloader,
            OfficialDownloadUrl: "https://github.com/deepseek-ai/deepseek-harness/releases",
            ChangelogUrl: "https://github.com/deepseek-ai/deepseek-harness/releases"),

        new AiToolDefinition(
            Id: "deepseek-harness-cli",
            DisplayName: "DeepSeek Harness CLI (dsh)",
            Category: AiToolCategory.CompanionCli,
            Description: "DeepSeek Harness 命令行与本地 Web 运行时（@deepseek-ai/dsh）",
            InstallMethod: AiToolInstallMethod.NpmGlobalOrWinget,
            NpmPackageName: "@deepseek-ai/dsh",
            CliCommandName: "dsh",
            OfficialDownloadUrl: "https://github.com/deepseek-ai/deepseek-harness",
            ChangelogUrl: "https://github.com/deepseek-ai/deepseek-harness/releases"),

        new AiToolDefinition(
            Id: "claude-code",
            DisplayName: "Claude Code CLI",
            Category: AiToolCategory.CompanionCli,
            Description: "Anthropic Claude Code 终端工具（npm / 官方原生安装脚本）",
            InstallMethod: AiToolInstallMethod.ClaudeCodeInstaller,
            NpmPackageName: "@anthropic-ai/claude-code",
            CliCommandName: "claude",
            OfficialDownloadUrl: "https://docs.anthropic.com/en/docs/claude-code",
            ChangelogUrl: "https://github.com/anthropics/claude-code/releases"),

        new AiToolDefinition(
            Id: "gemini-cli",
            DisplayName: "Gemini CLI",
            Category: AiToolCategory.CompanionCli,
            Description: "Google Gemini 官方开源终端工具",
            InstallMethod: AiToolInstallMethod.NpmGlobalOrWinget,
            NpmPackageName: "@google/gemini-cli",
            CliCommandName: "gemini",
            OfficialDownloadUrl: "https://github.com/google-gemini/gemini-cli",
            ChangelogUrl: "https://github.com/google-gemini/gemini-cli/releases"),

        new AiToolDefinition(
            Id: "opencode-cli",
            DisplayName: "OpenCode CLI",
            Category: AiToolCategory.CompanionCli,
            Description: "OpenCode 开源终端编程助手（npm / GitHub 原生二进制）",
            InstallMethod: AiToolInstallMethod.OpenCodeCliInstaller,
            NpmPackageName: "opencode-ai",
            WingetId: "anomalyco.opencode",
            CliCommandName: "opencode",
            OfficialDownloadUrl: "https://opencode.ai",
            ChangelogUrl: "https://github.com/anomalyco/opencode/releases"),

        new AiToolDefinition(
            Id: "aitoolmanager-self",
            DisplayName: "AIToolManager (本程序)",
            Category: AiToolCategory.SelfApp,
            Description: "检查当前管理器 GitHub Releases 最新版本",
            InstallMethod: AiToolInstallMethod.GitHubSelfRelease,
            OfficialDownloadUrl: "https://github.com/kaixin1995/AIToolManager/releases/latest",
            ChangelogUrl: "https://github.com/kaixin1995/AIToolManager/releases"),
    };
}
