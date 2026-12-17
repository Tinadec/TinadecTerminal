using System.Collections.Concurrent;
using TinadecTerminal.Probe;

namespace TinadecTerminal.ExternalAgents;

/// <summary>
/// Clean compile-time registry for external Agent CLI adapters (no dynamic assembly/plugin loader).
/// </summary>
public sealed class ExternalAgentRegistry
{
    private readonly ConcurrentDictionary<string, IExternalAgentAdapter> _adapters = new(StringComparer.OrdinalIgnoreCase);

    public void Register(IExternalAgentAdapter adapter)
    {
        ArgumentNullException.ThrowIfNull(adapter);
        if (string.IsNullOrWhiteSpace(adapter.AgentId))
            throw new ArgumentException("Adapter AgentId must not be empty.", nameof(adapter));

        _adapters[adapter.AgentId] = adapter;
    }

    public bool TryGet(string agentId, out IExternalAgentAdapter? adapter)
    {
        if (string.IsNullOrWhiteSpace(agentId))
        {
            adapter = null;
            return false;
        }
        return _adapters.TryGetValue(agentId, out adapter);
    }

    public IReadOnlyList<IExternalAgentAdapter> ListAdapters() =>
        _adapters.Values.OrderBy(a => a.AgentId, StringComparer.OrdinalIgnoreCase).ToArray();

    public async Task<IReadOnlyList<ExternalAgentDescriptor>> DiscoverAllAsync(CancellationToken cancellationToken = default)
    {
        var adapters = ListAdapters();
        var tasks = adapters.Select(a => a.ProbeAsync(cancellationToken));
        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;
    }

    /// <summary>
    /// Creates the default registry pre-populated with built-in compile-time adapters
    /// (Claude Code, Codex, OpenCode, Gemini CLI, and OpenCode ACP stdio bridge).
    /// </summary>
    public static ExternalAgentRegistry CreateDefault(
        ICommandRunner? commandRunner = null,
        IStdioProcessFactory? stdioFactory = null)
    {
        var runner = commandRunner ?? new ProcessCommandRunner();
        var factory = stdioFactory ?? new SystemStdioProcessFactory();
        var registry = new ExternalAgentRegistry();

        registry.Register(CliProcessAdapter.CreateClaudeCode(runner, factory));
        registry.Register(CliProcessAdapter.CreateCodex(runner, factory));
        registry.Register(CliProcessAdapter.CreateOpenCode(runner, factory));
        registry.Register(CliProcessAdapter.CreateGemini(runner, factory));
        registry.Register(new AcpStdioAdapter(
            name: "opencode",
            displayName: "OpenCode (ACP Stdio)",
            command: "opencode",
            acpArguments: ["acp"],
            commandRunner: runner,
            processFactory: factory));

        return registry;
    }
}
