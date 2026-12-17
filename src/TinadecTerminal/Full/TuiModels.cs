#if TINADEC_FULL_PROFILE
namespace TinadecTerminal.Full;

public enum WorkMode
{
    Solo,
    Plan,
    Team,
    Spec,
    Review,
    Correction,
    ArtEx,
}

public enum ExecutionBackend
{
    /// <summary>100% offline local headless Core engine.</summary>
    LocalCore,
    /// <summary>Zero-key model route borrowed from the user's primary machine via ProviderProxy.</summary>
    ProviderProxy,
}

public sealed record ProjectEntry(string ProjectId, string Name, string RootPath);

public sealed record TuiMessage(
    string Role, // user | assistant | system | tool
    string Content,
    DateTimeOffset Timestamp,
    WorkMode Mode,
    ExecutionBackend Backend);

public sealed record GatePromptState
{
    public required string GateId { get; init; }
    public required string GateKind { get; init; }
    public required string Title { get; init; }
    public required string Summary { get; init; }
    public required string Nonce { get; init; }
    public string Decision { get; init; } = "pending"; // pending | approved | rejected
}
#endif
