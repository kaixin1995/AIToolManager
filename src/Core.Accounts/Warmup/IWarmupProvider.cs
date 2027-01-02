namespace Core.Accounts.Warmup;

/// <summary>账号唤醒执行器抽象（先实现 Antigravity CLI，后续可无缝接入 Codex CLI）。</summary>
public interface IWarmupProvider
{
    WarmupProviderKind Kind { get; }
    bool IsImplemented { get; }
    string DisplayName { get; }

    Task<IReadOnlyList<WarmupAccountCandidate>> ListCandidatesAsync(CancellationToken ct = default);

    Task<WarmupExecutionResult> ExecuteWarmupAsync(
        WarmupAccountCandidate candidate,
        string model,
        string prompt,
        int timeoutSeconds,
        CancellationToken ct = default);

    Task<IReadOnlyList<string>> DiscoverModelsAsync(CancellationToken ct = default);
}
