using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinadecTerminal.Probe;

namespace TinadecTerminal.ExternalAgents;

/// <summary>
/// Abstraction over an interactive child process with stdin/stdout/stderr streams.
/// Enables deterministic unit testing of ACP and CLI stdio bridges without spawning real external agents.
/// </summary>
public interface IStdioProcess : IAsyncDisposable
{
    StreamWriter StandardInput { get; }
    StreamReader StandardOutput { get; }
    StreamReader StandardError { get; }
    Task<int> WaitForExitAsync(CancellationToken cancellationToken = default);
    void Kill();
}

public interface IStdioProcessFactory
{
    IStdioProcess Start(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environmentOverrides);
}

public sealed class SystemStdioProcessFactory : IStdioProcessFactory
{
    public IStdioProcess Start(
        string fileName,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        IReadOnlyDictionary<string, string?> environmentOverrides)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var arg in arguments)
            psi.ArgumentList.Add(arg);

        // Strip Tinadec internal secrets so child external CLIs cannot read node credentials.
        psi.Environment.Remove("TINADEC_NODE_TOKEN");
        psi.Environment.Remove("DENV_NODE_TOKEN");
        psi.Environment.Remove("Version");
        psi.Environment.Remove("Ice-Version");

        foreach (var (k, v) in environmentOverrides)
        {
            if (v is null)
                psi.Environment.Remove(k);
            else
                psi.Environment[k] = v;
        }

        var process = new Process { StartInfo = psi };
        if (!process.Start())
            throw new InvalidOperationException($"Failed to launch process '{fileName}'.");

        return new SystemStdioProcess(process);
    }

    private sealed class SystemStdioProcess(Process process) : IStdioProcess
    {
        public StreamWriter StandardInput => process.StandardInput;
        public StreamReader StandardOutput => process.StandardOutput;
        public StreamReader StandardError => process.StandardError;

        public async Task<int> WaitForExitAsync(CancellationToken cancellationToken = default)
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return process.ExitCode;
        }

        public void Kill()
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
        }

        public ValueTask DisposeAsync()
        {
            Kill();
            process.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// Agent Client Protocol (ACP) JSON-RPC 2.0 over stdio bridge adapter (`acp:<name>`).
/// </summary>
public sealed class AcpStdioAdapter : IExternalAgentAdapter
{
    private readonly string _command;
    private readonly IReadOnlyList<string> _acpArguments;
    private readonly ICommandRunner _commandRunner;
    private readonly IStdioProcessFactory _processFactory;

    public AcpStdioAdapter(
        string name,
        string displayName,
        string command,
        IReadOnlyList<string> acpArguments,
        ICommandRunner? commandRunner = null,
        IStdioProcessFactory? processFactory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);

        AgentId = name.StartsWith("acp:", StringComparison.OrdinalIgnoreCase) ? name : $"acp:{name}";
        DisplayName = displayName;
        _command = command;
        _acpArguments = acpArguments;
        _commandRunner = commandRunner ?? new ProcessCommandRunner();
        _processFactory = processFactory ?? new SystemStdioProcessFactory();
    }

    public string AgentId { get; }
    public string AdapterKind => "acp";
    public string DisplayName { get; }
    public IReadOnlyList<string> Capabilities => ["acp", "jsonrpc_stdio", "streaming", "code_edit"];

    public async Task<ExternalAgentDescriptor> ProbeAsync(CancellationToken cancellationToken = default)
    {
        var result = await _commandRunner.RunAsync(
            _command,
            ["--version"],
            timeout: TimeSpan.FromSeconds(3),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        var available = !result.NotFound && !result.TimedOut && result.ExitCode == 0;
        var version = available
            ? (!string.IsNullOrWhiteSpace(result.StdOut) ? result.StdOut : result.StdErr).Split('\n')[0].Trim()
            : string.Empty;

        return new ExternalAgentDescriptor
        {
            AgentId = AgentId,
            AdapterKind = AdapterKind,
            DisplayName = DisplayName,
            Version = version,
            Capabilities = Capabilities,
            Available = available,
        };
    }

    public async Task<ExternalAgentRunResult> ExecuteAsync(
        ExternalAgentRunRequest request,
        Func<string, ValueTask> onDelta,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!Directory.Exists(request.WorkingDirectory))
        {
            return new ExternalAgentRunResult
            {
                Ok = false,
                ErrorCode = "workspace_not_found",
                ErrorMessage = $"Working directory does not exist: '{request.WorkingDirectory}'.",
            };
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(request.Timeout);

        IStdioProcess process;
        try
        {
            process = _processFactory.Start(
                _command,
                _acpArguments,
                request.WorkingDirectory,
                new Dictionary<string, string?>
                {
                    ["TINADEC_NODE_TOKEN"] = null,
                    ["DENV_NODE_TOKEN"] = null,
                });
        }
        catch (Exception ex)
        {
            return new ExternalAgentRunResult
            {
                Ok = false,
                ErrorCode = "acp_launch_failed",
                ErrorMessage = ex.Message,
            };
        }

        await using (process)
        {
            try
            {
                // 1. Send ACP initialize
                var initRequest = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 1,
                    ["method"] = "initialize",
                    ["params"] = new JsonObject
                    {
                        ["protocolVersion"] = "2026-01",
                        ["clientInfo"] = new JsonObject
                        {
                            ["name"] = "TinadecTerminal",
                            ["version"] = "0.1.0",
                        },
                    },
                };
                await process.StandardInput.WriteLineAsync(initRequest.ToJsonString().AsMemory(), cts.Token).ConfigureAwait(false);

                // 2. Send session/prompt
                var promptRequest = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 2,
                    ["method"] = "session/prompt",
                    ["params"] = new JsonObject
                    {
                        ["dispatchId"] = request.DispatchId,
                        ["sessionId"] = request.SessionRef ?? request.DispatchId,
                        ["cwd"] = request.WorkingDirectory,
                        ["prompt"] = request.Prompt,
                    },
                };
                await process.StandardInput.WriteLineAsync(promptRequest.ToJsonString().AsMemory(), cts.Token).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(cts.Token).ConfigureAwait(false);
                process.StandardInput.Close();

                var summaryParts = new List<string>();
                string? finalSessionRef = request.SessionRef;

                while (!cts.Token.IsCancellationRequested)
                {
                    var line = await process.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
                    if (line is null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;

                        // Streaming notification: session/update or notifications/delta
                        if (root.TryGetProperty("method", out var methodProp))
                        {
                            var method = methodProp.GetString();
                            if (method is "session/update" or "notifications/delta"
                                && root.TryGetProperty("params", out var p))
                            {
                                var delta = ExtractDeltaText(p);
                                if (!string.IsNullOrEmpty(delta))
                                {
                                    summaryParts.Add(delta);
                                    await onDelta(delta).ConfigureAwait(false);
                                }
                            }
                            continue;
                        }

                        // JSON-RPC error response
                        if (root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
                        {
                            var msg = errProp.TryGetProperty("message", out var m) ? m.GetString() : "ACP error";
                            return new ExternalAgentRunResult
                            {
                                Ok = false,
                                ErrorCode = "acp_rpc_error",
                                ErrorMessage = msg ?? "ACP error",
                            };
                        }

                        // Response to id=2 (session/prompt)
                        if (root.TryGetProperty("id", out var idProp)
                            && idProp.ValueKind == JsonValueKind.Number
                            && idProp.GetInt32() == 2
                            && root.TryGetProperty("result", out var resProp))
                        {
                            if (resProp.TryGetProperty("sessionId", out var sid) && sid.ValueKind == JsonValueKind.String)
                                finalSessionRef = sid.GetString();
                            if (resProp.TryGetProperty("summary", out var sum) && sum.ValueKind == JsonValueKind.String)
                            {
                                var text = sum.GetString() ?? string.Empty;
                                if (!string.IsNullOrEmpty(text) && summaryParts.Count == 0)
                                {
                                    summaryParts.Add(text);
                                    await onDelta(text).ConfigureAwait(false);
                                }
                            }
                            break;
                        }
                    }
                    catch (JsonException)
                    {
                        // Non-JSON diagnostic line on stdout: forward as delta text.
                        summaryParts.Add(line);
                        await onDelta(line + "\n").ConfigureAwait(false);
                    }
                }

                var exitCode = await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                if (exitCode != 0 && summaryParts.Count == 0)
                {
                    var stderr = await process.StandardError.ReadToEndAsync(cts.Token).ConfigureAwait(false);
                    return new ExternalAgentRunResult
                    {
                        Ok = false,
                        ErrorCode = "acp_nonzero_exit",
                        ErrorMessage = string.IsNullOrWhiteSpace(stderr) ? $"ACP process exited with code {exitCode}." : stderr.Trim(),
                    };
                }

                return new ExternalAgentRunResult
                {
                    Ok = true,
                    Summary = string.Concat(summaryParts).Trim(),
                    SessionRef = finalSessionRef,
                };
            }
            catch (OperationCanceledException)
            {
                process.Kill();
                return new ExternalAgentRunResult
                {
                    Ok = false,
                    ErrorCode = cancellationToken.IsCancellationRequested ? "cancelled" : "timeout",
                    ErrorMessage = cancellationToken.IsCancellationRequested ? "ACP execution cancelled." : "ACP execution timed out.",
                };
            }
        }
    }

    private static string? ExtractDeltaText(JsonElement p)
    {
        if (p.TryGetProperty("delta", out var d) && d.ValueKind == JsonValueKind.String)
            return d.GetString();
        if (p.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
            return t.GetString();
        if (p.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String)
            return c.GetString();
        return null;
    }
}
