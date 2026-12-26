using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TinadecTerminal.Bus;

public sealed record DispatchReceipt(string Fingerprint, WireEnvelope? Outcome);

/// <summary>
/// Reserve the dispatch ID before entering an executor. A crash between reservation and
/// completion leaves an indeterminate run, never permission to repeat its side effects.
/// </summary>
internal sealed class DispatchJournal(string nodeId, string? bindingPath)
{
    private readonly ConcurrentDictionary<string, DispatchReceipt>? _volatile = bindingPath is null ? new(StringComparer.Ordinal) : null;

    private string PathFor(string id) => Path.Combine(bindingPath + ".dispatches",
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(nodeId + "\0" + id))) + ".json");

    public static string Fingerprint(SessionDispatchPayload dispatch) => Convert.ToHexStringLower(
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(dispatch, TerminalJsonContext.Default.SessionDispatchPayload)));

    // A null return means we won the reservation; otherwise this is a redelivery.
    public DispatchReceipt? Reserve(string id, string fingerprint)
    {
        var reservation = new DispatchReceipt(fingerprint, null);
        if (_volatile is not null)
        {
            var existing = _volatile.GetOrAdd(id, reservation);
            return ReferenceEquals(existing, reservation) ? null : existing;
        }

        var path = PathFor(id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        FileStream stream;
        try
        {
            stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
        catch (IOException) when (File.Exists(path))
        {
            using var input = File.OpenRead(path);
            return JsonSerializer.Deserialize(input, TerminalJsonContext.Default.DispatchReceipt)
                ?? throw new JsonException("Invalid dispatch receipt.");
        }
        using (stream)
        {
            JsonSerializer.Serialize(stream, reservation, TerminalJsonContext.Default.DispatchReceipt);
            stream.Flush(flushToDisk: true);
        }
        return null;
    }

    public bool TryAbandon(string id, string fingerprint)
    {
        var reservation = new DispatchReceipt(fingerprint, null);
        if (_volatile is not null)
            return _volatile.TryRemove(new KeyValuePair<string, DispatchReceipt>(id, reservation));

        var path = PathFor(id);
        try
        {
            using var input = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var existing = JsonSerializer.Deserialize(input, TerminalJsonContext.Default.DispatchReceipt);
            if (existing != reservation)
                return false;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return false;
        }

        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Complete(string id, string fingerprint, WireEnvelope outcome)
    {
        var receipt = new DispatchReceipt(fingerprint, outcome);
        if (_volatile is not null)
        {
            _volatile[id] = receipt;
            return;
        }

        var path = PathFor(id);
        var temp = path + ".tmp";
        using (var output = File.Create(temp))
        {
            JsonSerializer.Serialize(output, receipt, TerminalJsonContext.Default.DispatchReceipt);
            output.Flush(flushToDisk: true);
        }
        File.Move(temp, path, overwrite: true);
    }
}
