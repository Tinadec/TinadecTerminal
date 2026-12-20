#if TINADEC_FULL_PROFILE
namespace TinadecTerminal.Full.Tui;

public sealed record TuiCommandSuggestion(
    string InsertText,
    string DisplayLabel,
    string Description);

/// <summary>
/// Slash-command and argument autocomplete catalog for the interactive Tinadec TUI.
/// Supports top-level `/command` matching as well as argument completions for `/mode`, `/backend`,
/// `/project`, and `/agent`.
/// </summary>
public sealed class TuiCommandCatalog
{
    private static readonly (string Cmd, string Insert, string Desc)[] Commands =
    [
        ("/mode", "/mode ", "Switch engineering mode (Solo/Plan/Team/Spec/Review/Correction/ArtEx)"),
        ("/project", "/project ", "Switch active authorized workspace"),
        ("/sessions", "/sessions", "List persisted TinadecCore sessions"),
        ("/resume", "/resume ", "Resume a persisted Core session by ID or 'last'"),
        ("/new", "/new", "Start a fresh Core session"),
        ("/agent", "/agent ", "Dispatch prompt to a local external CLI or ACP agent"),
        ("/steer", "/steer ", "Send lossless mid-run steering guidance to the active Core run"),
        ("/cancel", "/cancel", "Cancel the currently running Core turn"),
        ("/backend", "/backend ", "Switch execution backend (local | proxy)"),
        ("/daemon", "/daemon", "Show always-on background daemon & Core status"),
        ("/approve", "/approve", "Approve pending gate prompt"),
        ("/reject", "/reject", "Reject pending gate prompt"),
        ("/status", "/status", "Show active project, mode, session, and backend status"),
        ("/clear", "/clear", "Clear current transcript view"),
        ("/help", "/help", "Show available slash commands"),
        ("/detach", "/detach", "Detach TUI (background daemon & Denv node stay alive)"),
        ("/quit", "/quit", "Detach and exit TUI"),
    ];

    public IReadOnlyList<TuiCommandSuggestion> Match(
        string rawInput,
        IEnumerable<string>? projectNames = null,
        IEnumerable<string>? agentIds = null,
        int maxResults = 8)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            return [];

        var trimmedStart = rawInput.TrimStart();
        if (!trimmedStart.StartsWith('/'))
            return [];

        var spaceIdx = trimmedStart.IndexOf(' ');
        if (spaceIdx < 0)
        {
            var prefix = trimmedStart.ToLowerInvariant();
            return Commands
                .Where(c => c.Cmd.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                .Take(maxResults)
                .Select(c => new TuiCommandSuggestion(c.Insert, c.Cmd, c.Desc))
                .ToArray();
        }

        var cmd = trimmedStart[..spaceIdx].ToLowerInvariant();
        var argPrefix = trimmedStart[(spaceIdx + 1)..].TrimStart();
        // Only complete the first argument token (e.g. `/agent agy` -> not after prompt begins)
        if (argPrefix.Contains(' '))
            return [];

        return cmd switch
        {
            "/mode" => Enum.GetNames<WorkMode>()
                .Where(m => m.StartsWith(argPrefix, StringComparison.OrdinalIgnoreCase))
                .Take(maxResults)
                .Select(m => new TuiCommandSuggestion($"/mode {m}", $"/mode {m}", $"Switch to {m} mode"))
                .ToArray(),

            "/backend" => new[] { ("local", "Always-on TinadecCore backend"), ("proxy", "Zero-key ProviderProxy route") }
                .Where(b => b.Item1.StartsWith(argPrefix, StringComparison.OrdinalIgnoreCase))
                .Select(b => new TuiCommandSuggestion($"/backend {b.Item1}", $"/backend {b.Item1}", b.Item2))
                .ToArray(),

            "/project" => (projectNames ?? [])
                .Where(p => p.Contains(argPrefix, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(p => p.StartsWith(argPrefix, StringComparison.OrdinalIgnoreCase))
                .Take(maxResults)
                .Select(p => new TuiCommandSuggestion($"/project {p}", $"/project {p}", "Switch active project"))
                .ToArray(),

            "/agent" => (agentIds ?? ["antigravity", "claude_code", "codex", "opencode", "gemini", "cursor", "copilot", "acp:opencode"])
                .Where(a => a.Contains(argPrefix, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(a => a.StartsWith(argPrefix, StringComparison.OrdinalIgnoreCase))
                .Take(maxResults)
                .Select(a => new TuiCommandSuggestion($"/agent {a} ", $"/agent {a}", $"Dispatch to {a}"))
                .ToArray(),

            "/resume" => new[] { "last" }
                .Where(x => x.StartsWith(argPrefix, StringComparison.OrdinalIgnoreCase))
                .Select(x => new TuiCommandSuggestion($"/resume {x}", $"/resume {x}", "Resume most recent Core session"))
                .ToArray(),

            _ => [],
        };
    }
}
#endif
