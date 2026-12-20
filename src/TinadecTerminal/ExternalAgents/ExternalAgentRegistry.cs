using System.Collections.Concurrent;
using TinadecTerminal.Probe;
using TinadecTerminal.Tools;

namespace TinadecTerminal.ExternalAgents;

/// <summary>
/// Clean compile-time registry for external Agent CLI adapters (no dynamic assembly/plugin loader).
/// Bridges local Antigravity (`agy`), Claude Code, Codex, OpenCode, Gemini CLI, Cursor CLI,
/// GitHub Copilot CLI, and ACP stdio endpoints directly into TinadecDenv.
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
        var key = agentId.Trim();
        if (_adapters.TryGetValue(key, out adapter))
            return true;

        var alias = key.ToLowerInvariant() switch
        {
            "agy" or "antigravity-cli" => "antigravity",
            "claude" or "claude-code" => "claude_code",
            "codex-cli" => "codex",
            "open-code" => "opencode",
            "gemini_cli" or "gemini-cli" => "gemini",
            "cursor-agent" or "cursor-cli" => "cursor",
            "gh-copilot" or "github-copilot" => "copilot",
            _ => null,
        };
        if (alias is not null && _adapters.TryGetValue(alias, out adapter))
            return true;

        adapter = null;
        return false;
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
    /// (Antigravity, Claude Code, Codex, OpenCode, Gemini CLI, Cursor CLI, Copilot CLI, and ACP bridges).
    /// </summary>
    public static ExternalAgentRegistry CreateDefault(
        ICommandRunner? commandRunner = null,
        IStdioProcessFactory? stdioFactory = null,
        PtySessionManager? ptyManager = null)
    {
        var runner = commandRunner ?? new ProcessCommandRunner();
        var factory = stdioFactory ?? new SystemStdioProcessFactory();
        var pty = ptyManager ?? new PtySessionManager();
        var registry = new ExternalAgentRegistry();

        registry.Register(CliProcessAdapter.CreateAntigravity(runner, factory));
        registry.Register(CliProcessAdapter.CreateClaudeCode(runner, factory));
        registry.Register(CliProcessAdapter.CreateCodex(runner, factory));
        registry.Register(CliProcessAdapter.CreateOpenCode(runner, factory));
        registry.Register(CliProcessAdapter.CreateGemini(runner, factory));
        registry.Register(CliProcessAdapter.CreateCursor(runner, factory));
        registry.Register(CliProcessAdapter.CreateCopilot(runner, factory));
        registry.Register(new AcpStdioAdapter("opencode", "OpenCode (ACP Stdio)", "opencode", ["acp"], runner, factory, pty));
        registry.Register(new AcpStdioAdapter("claude", "Claude Code (ACP Stdio)", "claude-code-acp", [], runner, factory, pty));
        registry.Register(new AcpStdioAdapter("codex", "Codex (ACP Stdio)", "codex-acp", [], runner, factory, pty));
        registry.Register(new AcpStdioAdapter("antigravity", "Antigravity (ACP Stdio)", "agy-acp", [], runner, factory, pty));

        return registry;
    }
}
