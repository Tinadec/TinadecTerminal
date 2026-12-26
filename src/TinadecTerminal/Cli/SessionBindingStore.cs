using System.Text.Json;
using System.Text.Json.Serialization;
using TinadecTerminal.Bus;

namespace TinadecTerminal.Cli;

public sealed record SessionBindingEntry
{
    [JsonPropertyName("binding_key")]
    public required string BindingKey { get; init; }

    [JsonPropertyName("thread_id")]
    public string ThreadId { get; init; } = string.Empty;

    [JsonPropertyName("office_session_id")]
    public string OfficeSessionId { get; init; } = string.Empty;

    [JsonPropertyName("workspace_id")]
    public string WorkspaceId { get; init; } = string.Empty;

    [JsonPropertyName("executor_kind")]
    public string ExecutorKind { get; init; } = string.Empty;

    [JsonPropertyName("agent_id")]
    public string AgentId { get; init; } = string.Empty;

    [JsonPropertyName("external_session_ref")]
    public string ExternalSessionRef { get; init; } = string.Empty;

    [JsonPropertyName("archived")]
    public bool Archived { get; init; }

    [JsonPropertyName("updated_at_unix_ms")]
    public long UpdatedAtUnixMs { get; init; }
}

public sealed record SessionBindingsDocument
{
    [JsonPropertyName("version")]
    public int Version { get; init; } = 1;

    [JsonPropertyName("bindings")]
    public List<SessionBindingEntry> Bindings { get; init; } = [];
}

/// <summary>
/// Lightweight Layer 0 persistent binding store (`~/.tinadec/terminal/bindings.json`) mapping
/// Denv thread/session IDs to real external CLI session IDs / ACP session IDs / Core session pointers
/// so daemon restarts never break multi-turn session resumption.
/// </summary>
public sealed class SessionBindingStore
{
    private readonly string _path;
    private readonly object _lock = new();

    public SessionBindingStore(string? path = null)
    {
        if (!string.IsNullOrWhiteSpace(path))
        {
            _path = path;
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            _path = Path.Combine(home, ".tinadec", "terminal", "bindings.json");
        }
    }

    public string FilePath => _path;

    public SessionBindingEntry? TryGet(string bindingKey)
    {
        if (string.IsNullOrWhiteSpace(bindingKey)) return null;
        lock (_lock)
        {
            var doc = LoadLocked();
            return doc.Bindings.FirstOrDefault(b => b.BindingKey == bindingKey);
        }
    }

    // Legacy releases keyed sessions by thread. Claim the matching legacy entry exactly
    // once, so two composite scopes sharing that thread cannot both resume its session.
    internal string? ResolveSession(string bindingKey, SessionDispatchPayload dispatch, string agentId)
    {
        lock (_lock)
        {
            var doc = LoadLocked();
            var index = doc.Bindings.FindIndex(b => b.BindingKey == bindingKey);
            if (index < 0 && !string.IsNullOrWhiteSpace(dispatch.ThreadId))
                index = doc.Bindings.FindIndex(b => b.BindingKey == dispatch.ThreadId);
            if (index < 0) return null;

            var entry = doc.Bindings[index];
            if (entry.WorkspaceId != dispatch.ProjectId || entry.AgentId != agentId
                || entry.ExecutorKind != dispatch.ExecutorKind || string.IsNullOrWhiteSpace(entry.ExternalSessionRef)
                || (!string.IsNullOrWhiteSpace(entry.ThreadId) && entry.ThreadId != dispatch.ThreadId))
                return null;

            if (entry.BindingKey != bindingKey)
            {
                doc.Bindings[index] = entry with { BindingKey = bindingKey, ThreadId = dispatch.ThreadId };
                SaveLocked(doc);
            }
            return entry.ExternalSessionRef;
        }
    }

    public IReadOnlyList<SessionBindingEntry> ListAll()
    {
        lock (_lock)
        {
            return LoadLocked().Bindings
                .OrderByDescending(b => b.UpdatedAtUnixMs)
                .ToArray();
        }
    }

    public void Upsert(SessionBindingEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        lock (_lock)
        {
            var doc = LoadLocked();
            var idx = doc.Bindings.FindIndex(b => string.Equals(b.BindingKey, entry.BindingKey, StringComparison.Ordinal));
            // Read archive state inside the same critical section as the commit. This
            // also picks up archive-only markers created while the first run was active.
            var thread = string.IsNullOrWhiteSpace(entry.ThreadId)
                ? null : doc.Bindings.FirstOrDefault(b => b.ThreadId == entry.ThreadId);
            var stamped = entry with
            {
                Archived = thread?.Archived ?? entry.Archived,
                UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            if (idx >= 0)
                doc.Bindings[idx] = stamped;
            else
                doc.Bindings.Add(stamped);

            // Keep bounded size (most recent 500 bindings)
            if (doc.Bindings.Count > 500)
            {
                doc.Bindings.Sort((a, b) => b.UpdatedAtUnixMs.CompareTo(a.UpdatedAtUnixMs));
                doc.Bindings.RemoveRange(500, doc.Bindings.Count - 500);
            }

            SaveLocked(doc);
        }
    }

    public void SetArchived(string threadOrBindingKey, bool archived)
    {
        if (string.IsNullOrWhiteSpace(threadOrBindingKey)) return;
        lock (_lock)
        {
            var doc = LoadLocked();
            var updatedAny = false;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (var i = 0; i < doc.Bindings.Count; i++)
            {
                var b = doc.Bindings[i];
                if (string.Equals(b.BindingKey, threadOrBindingKey, StringComparison.Ordinal)
                    || string.Equals(b.ThreadId, threadOrBindingKey, StringComparison.Ordinal))
                {
                    doc.Bindings[i] = b with { Archived = archived, UpdatedAtUnixMs = now };
                    updatedAny = true;
                }
            }

            if (!updatedAny)
            {
                doc.Bindings.Add(new SessionBindingEntry
                {
                    BindingKey = threadOrBindingKey,
                    ThreadId = threadOrBindingKey,
                    Archived = archived,
                    UpdatedAtUnixMs = now,
                });
            }

            SaveLocked(doc);
        }
    }

    private SessionBindingsDocument LoadLocked()
    {
        if (!File.Exists(_path))
            return new SessionBindingsDocument();
        using var input = File.OpenRead(_path);
        return JsonSerializer.Deserialize(input, TerminalJsonContext.Default.SessionBindingsDocument)
            ?? throw new JsonException("Invalid session binding document.");
    }

    private void SaveLocked(SessionBindingsDocument doc)
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(doc, TerminalJsonContext.Indented.SessionBindingsDocument);
        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, _path, overwrite: true);
    }
}
