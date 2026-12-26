using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using TinadecTerminal.Bus;

namespace TinadecTerminal.Cli;

public sealed record DaemonDiscoveryManifest
{
    [JsonPropertyName("schema")]
    public string Schema { get; init; } = DaemonManager.ManifestSchema;

    [JsonPropertyName("pid")]
    public int Pid { get; init; }

    [JsonPropertyName("profile")]
    public string Profile { get; init; } = CommandRouter.CompiledProfile;

    [JsonPropertyName("ring")]
    public string Ring { get; init; } = "hand";

    [JsonPropertyName("version")]
    public string Version { get; init; } = CommandRouter.ProductVersion;

    [JsonPropertyName("core_url")]
    public string CoreUrl { get; init; } = string.Empty;

    [JsonPropertyName("node_id")]
    public string NodeId { get; init; } = string.Empty;

    [JsonPropertyName("log_path")]
    public string LogPath { get; init; } = string.Empty;

    [JsonPropertyName("strict_opt_in")]
    public bool StrictOptIn { get; init; }

    [JsonPropertyName("started_at_unix_ms")]
    public long StartedAtUnixMs { get; init; }
}

internal sealed class DaemonPolicyMismatchException(int pid) : InvalidOperationException(
    $"Daemon PID {pid} does not report strict mode. Run 'tinadec daemon stop' then 'tinadec daemon start --strict' before reconnecting.");

/// <summary>
/// Manages the always-on TinadecTerminal background daemon lifecycle:
/// - Writes/reads `~/.tinadec/terminal/daemon.json`
/// - Supports `tinadec daemon start|stop|status|logs`
/// - Allows the TUI frontend (`tinadec` / `tinadec tui`) to discover and attach to the running
///   backend, or silently start it on demand without coupling UI lifetime to backend lifetime.
/// </summary>
public sealed class DaemonManager
{
    public const string ManifestSchema = "tinadec.terminal.daemon/v1";

    private readonly string _baseDir;

    public DaemonManager(string? baseDir = null)
    {
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            _baseDir = baseDir;
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            _baseDir = Path.Combine(home, ".tinadec", "terminal");
        }
    }

    public string BaseDirectory => _baseDir;
    public string ManifestPath => Path.Combine(_baseDir, "daemon.json");
    public string LogPath => Path.Combine(_baseDir, "logs", "daemon.log");
    public string CoreDataDirectory => Path.Combine(_baseDir, "core-data");

    public DaemonDiscoveryManifest? ReadManifest()
    {
        if (!File.Exists(ManifestPath))
            return null;
        try
        {
            var json = File.ReadAllText(ManifestPath);
            var parsed = JsonSerializer.Deserialize(json, TerminalJsonContext.Default.DaemonDiscoveryManifest);
            return parsed is not null && string.Equals(parsed.Schema, ManifestSchema, StringComparison.Ordinal)
                ? parsed
                : null;
        }
        catch
        {
            return null;
        }
    }

    public void WriteManifest(DaemonDiscoveryManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        Directory.CreateDirectory(_baseDir);
        var json = JsonSerializer.Serialize(manifest, TerminalJsonContext.Indented.DaemonDiscoveryManifest);
        var tmp = ManifestPath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, ManifestPath, overwrite: true);
    }

    public void ClearManifest(int? onlyIfPid = null)
    {
        try
        {
            if (onlyIfPid.HasValue)
            {
                var current = ReadManifest();
                if (current is not null && current.Pid != onlyIfPid.Value)
                    return;
            }
            if (File.Exists(ManifestPath))
                File.Delete(ManifestPath);
        }
        catch
        {
            // Ignore cleanup race.
        }
    }

    public bool IsRunning(out DaemonDiscoveryManifest? manifest)
    {
        manifest = ReadManifest();
        if (manifest is null || manifest.Pid <= 0)
        {
            manifest = null;
            return false;
        }

        if (!IsProcessAlive(manifest.Pid))
        {
            ClearManifest(manifest.Pid);
            manifest = null;
            return false;
        }

        return true;
    }

    internal DaemonDiscoveryManifest? FindCompatibleDaemon(bool strictOptIn)
    {
        if (!IsRunning(out var running) || running is null)
            return null;
        // A legacy or relaxed manifest cannot attest to strict mode. Never attach, kill, or replace it.
        if (strictOptIn && !running.StrictOptIn)
            throw new DaemonPolicyMismatchException(running.Pid);
        return running;
    }

    public async Task<DaemonDiscoveryManifest?> EnsureStartedAsync(
        string ring,
        string? workspacePath = null,
        TimeSpan? waitTimeout = null,
        CancellationToken cancellationToken = default,
        bool strictOptIn = false)
    {
        if (FindCompatibleDaemon(strictOptIn) is { } existing)
            return existing;

        var launched = SpawnBackgroundDaemon(ring, workspacePath, strictOptIn);
        if (!launched)
            return null;

        var deadline = DateTimeOffset.UtcNow + (waitTimeout ?? TimeSpan.FromSeconds(15));
        while (DateTimeOffset.UtcNow < deadline && !cancellationToken.IsCancellationRequested)
        {
            if (FindCompatibleDaemon(strictOptIn) is { } started)
            {
                if (string.IsNullOrWhiteSpace(started.CoreUrl))
                    return started;

                // Wait until Core health endpoint responds when running full profile
                if (await ProbeCoreHealthAsync(started.CoreUrl, cancellationToken).ConfigureAwait(false))
                    return started;
            }

            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }

        return FindCompatibleDaemon(strictOptIn);
    }

    public bool SpawnBackgroundDaemon(string ring, string? workspacePath = null, bool strictOptIn = false)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
            return false;

        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);

        var psi = new ProcessStartInfo
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
        };

        // Handle both self-contained/AOT executable (`tinadec`) and `dotnet tinadec.dll` dev invocation.
        var fileName = Path.GetFileNameWithoutExtension(exePath);
        if (fileName.Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var entryDll = Path.Combine(AppContext.BaseDirectory, "tinadec.dll");
            if (!File.Exists(entryDll))
                return false;
            psi.FileName = exePath;
            psi.ArgumentList.Add(entryDll);
        }
        else
        {
            psi.FileName = exePath;
        }

        psi.ArgumentList.Add("daemon");
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add(string.Equals(ring, "brain", StringComparison.OrdinalIgnoreCase) ? "--brain" : "--hand");
        if (strictOptIn) psi.ArgumentList.Add("--strict");
        if (!string.IsNullOrWhiteSpace(workspacePath))
        {
            psi.ArgumentList.Add("--workspace");
            psi.ArgumentList.Add(workspacePath);
        }

        psi.Environment["TINADEC_DAEMON_LOG"] = LogPath;
        psi.Environment["TINADEC_DAEMON_BASE_DIR"] = _baseDir;

        var proc = Process.Start(psi);
        return proc is not null;
    }

    public bool Stop(out string message)
    {
        if (!IsRunning(out var manifest) || manifest is null)
        {
            message = "TinadecTerminal daemon is not running.";
            return false;
        }

        try
        {
            using var proc = Process.GetProcessById(manifest.Pid);
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(5000);
            }
            ClearManifest(manifest.Pid);
            message = $"Stopped TinadecTerminal daemon (PID {manifest.Pid}).";
            return true;
        }
        catch (Exception ex)
        {
            ClearManifest(manifest.Pid);
            message = $"Daemon stop completed with warning: {ex.Message}";
            return true;
        }
    }

    public IReadOnlyList<string> ReadLogTail(int lines = 80)
    {
        if (!File.Exists(LogPath))
            return [];

        try
        {
            using var fs = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(fs);
            var queue = new Queue<string>(Math.Max(1, lines));
            while (reader.ReadLine() is { } line)
            {
                if (queue.Count >= lines)
                    queue.Dequeue();
                queue.Enqueue(line);
            }
            return queue.ToArray();
        }
        catch
        {
            return [];
        }
    }

    public void AppendLog(string message)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            var line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}";
            File.AppendAllText(LogPath, line);
        }
        catch
        {
            // Logging must never crash daemon operations.
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> ProbeCoreHealthAsync(string coreUrl, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
            using var resp = await http.GetAsync($"{coreUrl.TrimEnd('/')}/api/v1/health", ct).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }
}
