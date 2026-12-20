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
            return doc.Bindings.FirstOrDefault(b =>
                string.Equals(b.BindingKey, bindingKey, StringComparison.Ordinal)
                || (!string.IsNullOrWhiteSpace(b.ThreadId) && string.Equals(b.ThreadId, bindingKey, StringComparison.Ordinal)));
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
            var stamped = entry with { UpdatedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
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
        try
        {
            var json = File.ReadAllText(_path);
            return JsonSerializer.Deserialize(json, TerminalJsonContext.Default.SessionBindingsDocument)
                ?? new SessionBindingsDocument();
        }
        catch
        {
            return new SessionBindingsDocument();
        }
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
