namespace Core.Accounts.Warmup;

/// <summary>Codex 定时唤醒占位实现（架构与配置已预留，后续按同样隔离 CLI 方案接入）。</summary>
public sealed class CodexWarmupProviderStub : IWarmupProvider
{
    public WarmupProviderKind Kind => WarmupProviderKind.Codex;
    public bool IsImplemented => false;
    public string DisplayName => "Codex (预留)";

    public Task<IReadOnlyList<WarmupAccountCandidate>> ListCandidatesAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<WarmupAccountCandidate>>(Array.Empty<WarmupAccountCandidate>());

    public Task<WarmupExecutionResult> ExecuteWarmupAsync(
        WarmupAccountCandidate candidate,
        string model,
        string prompt,
        int timeoutSeconds,
        CancellationToken ct = default)
        => Task.FromResult(new WarmupExecutionResult(
            false, prompt, "", 0, null, "Codex 定时唤醒将在后续版本接入"));

    public Task<IReadOnlyList<string>> DiscoverModelsAsync(CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());
}
