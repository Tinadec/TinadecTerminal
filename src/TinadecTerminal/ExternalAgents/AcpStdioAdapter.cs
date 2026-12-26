using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TinadecTerminal.Probe;
using TinadecTerminal.Security;
using TinadecTerminal.Tools;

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
        psi.Environment.Remove("TINADEC_HOST_CONTROL");
        psi.Environment.Remove("TINADEC_DENV_TOKEN");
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
/// Full bidirectional Agent Client Protocol (ACP) JSON-RPC 2.0 over stdio bridge adapter (`acp:<name>`).
/// Supports strict `initialize -> session/new|load -> session/prompt` handshake, bidirectional
/// `session/request_permission`, workspace-bounded `fs/read_text_file` &amp; `fs/write_text_file`,
/// native PTY-backed `terminal/*` callbacks, structured `session/update` parsing, and `session/cancel`.
/// </summary>
public sealed class AcpStdioAdapter : IExternalAgentAdapter
{
    private readonly string _command;
    private readonly IReadOnlyList<string> _acpArguments;
    private readonly ICommandRunner _commandRunner;
    private readonly IStdioProcessFactory _processFactory;
    private readonly PtySessionManager _ptyManager;

    public AcpStdioAdapter(
        string name,
        string displayName,
        string command,
        IReadOnlyList<string> acpArguments,
        ICommandRunner? commandRunner = null,
        IStdioProcessFactory? processFactory = null,
        PtySessionManager? ptyManager = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);

        AgentId = name.StartsWith("acp:", StringComparison.OrdinalIgnoreCase) ? name : $"acp:{name}";
        DisplayName = displayName;
        _command = command;
        _acpArguments = acpArguments;
        _commandRunner = commandRunner ?? new ProcessCommandRunner();
        _processFactory = processFactory ?? new SystemStdioProcessFactory();
        _ptyManager = ptyManager ?? new PtySessionManager();
    }

    public string AgentId { get; }
    public string AdapterKind => "acp";
    public string DisplayName { get; }
    public IReadOnlyList<string> Capabilities => ["acp", "jsonrpc_stdio", "streaming", "code_edit", "tool_approval", "session_resume"];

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

        cancellationToken.ThrowIfCancellationRequested();
        var boundary = new WorkspaceBoundary("acp_ws", request.WorkingDirectory);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(request.Timeout);

        IStdioProcess process;
        try
        {
            process = _processFactory.Start(
                _command,
                _acpArguments,
                boundary.WritableRoot,
                new Dictionary<string, string?>
                {
                    ["TINADEC_NODE_TOKEN"] = null,
                    ["DENV_NODE_TOKEN"] = null,
                    ["TINADEC_HOST_CONTROL"] = null,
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

        var ownedTerminals = new HashSet<string>(StringComparer.Ordinal);
        string? finalSessionRef = request.SessionRef;
        await using (process)
        {
            try
            {
                var stdinLock = new SemaphoreSlim(1, 1);
                async Task WriteJsonAsync(JsonObject obj)
                {
                    await stdinLock.WaitAsync(cts.Token).ConfigureAwait(false);
                    try
                    {
                        await process.StandardInput.WriteLineAsync(obj.ToJsonString().AsMemory(), cts.Token).ConfigureAwait(false);
                        await process.StandardInput.FlushAsync(cts.Token).ConfigureAwait(false);
                    }
                    finally
                    {
                        stdinLock.Release();
                    }
                }

                // 1. Send ACP initialize with client capabilities (fs + terminal)
                var initRequest = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 1,
                    ["method"] = "initialize",
                    ["params"] = new JsonObject
                    {
                        ["protocolVersion"] = 1,
                        ["clientInfo"] = new JsonObject
                        {
                            ["name"] = "TinadecTerminal",
                            ["version"] = "0.1.0",
                        },
                        ["clientCapabilities"] = new JsonObject
                        {
                            ["fs"] = new JsonObject
                            {
                                ["readTextFile"] = true,
                                ["writeTextFile"] = true,
                            },
                            ["terminal"] = true,
                        },
                    },
                };
                await WriteJsonAsync(initRequest).ConfigureAwait(false);

                var summaryParts = new List<string>();
                var sessionCreateId = -1;
                var promptRequestId = 0;
                var promptSent = false;
                var promptCompleted = false;

                async Task SendSessionPromptAsync(int reqId, string sessionId)
                {
                    promptRequestId = reqId;
                    promptSent = true;
                    var promptReq = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = reqId,
                        ["method"] = "session/prompt",
                        ["params"] = new JsonObject
                        {
                            ["dispatchId"] = request.DispatchId,
                            ["sessionId"] = sessionId,
                            ["cwd"] = boundary.WritableRoot,
                            ["prompt"] = new JsonArray(
                                (JsonNode)new JsonObject { ["type"] = "text", ["text"] = request.Prompt }),
                        },
                    };
                    await WriteJsonAsync(promptReq).ConfigureAwait(false);
                }

                while (!cts.Token.IsCancellationRequested)
                {
                    var line = await process.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
                    if (line is null) break;
                    if (string.IsNullOrWhiteSpace(line)) continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (root.ValueKind != JsonValueKind.Object) continue;

                        var hasMethod = root.TryGetProperty("method", out var methodProp) && methodProp.ValueKind == JsonValueKind.String;
                        var method = hasMethod ? methodProp.GetString() : null;
                        var hasId = root.TryGetProperty("id", out var idProp) && idProp.ValueKind is JsonValueKind.Number or JsonValueKind.String;

                        // Server-to-client notifications & requests
                        if (hasMethod && !string.IsNullOrWhiteSpace(method))
                        {
                            var hasParams = root.TryGetProperty("params", out var p) && p.ValueKind == JsonValueKind.Object;

                            if (method is "session/update" or "notifications/delta" && hasParams)
                            {
                                await HandleSessionUpdateAsync(p, summaryParts, onDelta, request.OnEvent, finalSessionRef).ConfigureAwait(false);
                                continue;
                            }

                            if (hasId && string.Equals(method, "session/request_permission", StringComparison.OrdinalIgnoreCase))
                            {
                                await HandlePermissionCallbackAsync(idProp, hasParams ? p : default, request, WriteJsonAsync, cts.Token).ConfigureAwait(false);
                                continue;
                            }

                            if (hasId && string.Equals(method, "fs/read_text_file", StringComparison.OrdinalIgnoreCase))
                            {
                                await HandleFsReadAsync(idProp, hasParams ? p : default, request, boundary, WriteJsonAsync, cts.Token).ConfigureAwait(false);
                                continue;
                            }

                            if (hasId && string.Equals(method, "fs/write_text_file", StringComparison.OrdinalIgnoreCase))
                            {
                                await HandleFsWriteAsync(idProp, hasParams ? p : default, request, boundary, WriteJsonAsync, cts.Token).ConfigureAwait(false);
                                continue;
                            }

                            if (hasId && method.StartsWith("terminal/", StringComparison.OrdinalIgnoreCase))
                            {
                                await HandleTerminalCallbackAsync(method, idProp, hasParams ? p : default, request, boundary, ownedTerminals, WriteJsonAsync, cts.Token).ConfigureAwait(false);
                                continue;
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

                        // JSON-RPC result response
                        if (hasId && idProp.ValueKind == JsonValueKind.Number && root.TryGetProperty("result", out var resProp))
                        {
                            var numId = idProp.GetInt32();

                            // Response to id=1 (initialize)
                            if (numId == 1 && !promptSent)
                            {
                                // Check if agent advertises ACP v1 capabilities -> do strict session/new or session/load.
                                var supportsLoad = resProp.ValueKind == JsonValueKind.Object
                                    && resProp.TryGetProperty("agentCapabilities", out var caps)
                                    && caps.ValueKind == JsonValueKind.Object
                                    && caps.TryGetProperty("loadSession", out var ls)
                                    && ls.ValueKind == JsonValueKind.True;
                                var hasAgentCaps = resProp.ValueKind == JsonValueKind.Object
                                    && (resProp.TryGetProperty("agentCapabilities", out _)
                                        || (resProp.TryGetProperty("protocolVersion", out var pv) && pv.ValueKind == JsonValueKind.Number));

                                if (hasAgentCaps)
                                {
                                    sessionCreateId = 2;
                                    if (!string.IsNullOrWhiteSpace(request.SessionRef) && supportsLoad)
                                    {
                                        await WriteJsonAsync(new JsonObject
                                        {
                                            ["jsonrpc"] = "2.0",
                                            ["id"] = sessionCreateId,
                                            ["method"] = "session/load",
                                            ["params"] = new JsonObject
                                            {
                                                ["sessionId"] = request.SessionRef,
                                                ["cwd"] = boundary.WritableRoot,
                                                ["mcpServers"] = new JsonArray(),
                                            },
                                        }).ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        await WriteJsonAsync(new JsonObject
                                        {
                                            ["jsonrpc"] = "2.0",
                                            ["id"] = sessionCreateId,
                                            ["method"] = "session/new",
                                            ["params"] = new JsonObject
                                            {
                                                ["cwd"] = boundary.WritableRoot,
                                                ["mcpServers"] = new JsonArray(),
                                            },
                                        }).ConfigureAwait(false);
                                    }
                                }
                                else
                                {
                                    // Legacy agents without session capabilities accept session/prompt directly.
                                    await SendSessionPromptAsync(2, request.SessionRef ?? request.DispatchId).ConfigureAwait(false);
                                }
                                continue;
                            }

                            // Response to session/new or session/load
                            if (numId == sessionCreateId && !promptSent)
                            {
                                if (resProp.ValueKind == JsonValueKind.Object
                                    && resProp.TryGetProperty("sessionId", out var sidEl)
                                    && sidEl.ValueKind == JsonValueKind.String
                                    && !string.IsNullOrWhiteSpace(sidEl.GetString()))
                                {
                                    finalSessionRef = sidEl.GetString();
                                }
                                await SendSessionPromptAsync(3, finalSessionRef ?? request.DispatchId).ConfigureAwait(false);
                                continue;
                            }

                            // Response to session/prompt
                            if (promptSent && numId == promptRequestId)
                            {
                                if (resProp.ValueKind == JsonValueKind.Object && ReadString(resProp, "stopReason") == "cancelled")
                                    return new ExternalAgentRunResult { Ok = false, ErrorCode = "cancelled", ErrorMessage = "ACP execution cancelled." };
                                promptCompleted = true;
                                if (resProp.ValueKind == JsonValueKind.Object
                                    && resProp.TryGetProperty("sessionId", out var sid)
                                    && sid.ValueKind == JsonValueKind.String)
                                {
                                    finalSessionRef = sid.GetString();
                                }
                                if (resProp.ValueKind == JsonValueKind.Object
                                    && resProp.TryGetProperty("summary", out var sum)
                                    && sum.ValueKind == JsonValueKind.String)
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
                    }
                    catch (JsonException)
                    {
                        summaryParts.Add(line);
                        await onDelta(line + "\n").ConfigureAwait(false);
                    }
                }

                try { process.StandardInput.Close(); } catch { }
                var exitCode = await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                if (exitCode != 0)
                {
                    var stderr = await process.StandardError.ReadToEndAsync(cts.Token).ConfigureAwait(false);
                    return new ExternalAgentRunResult
                    {
                        Ok = false,
                        ErrorCode = "acp_nonzero_exit",
                        ErrorMessage = string.IsNullOrWhiteSpace(stderr) ? $"ACP process exited with code {exitCode}." : stderr.Trim(),
                    };
                }

                if (!promptCompleted)
                    return new ExternalAgentRunResult { Ok = false, ErrorCode = "acp_incomplete", ErrorMessage = "ACP stream ended without a prompt response." };

                return new ExternalAgentRunResult
                {
                    Ok = true,
                    Summary = string.Concat(summaryParts).Trim(),
                    SessionRef = finalSessionRef,
                };
            }
            catch (OperationCanceledException)
            {
                try
                {
                    var cancelNotif = new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["method"] = "session/cancel",
                        ["params"] = new JsonObject { ["sessionId"] = finalSessionRef ?? request.DispatchId },
                    };
                    process.StandardInput.WriteLine(cancelNotif.ToJsonString());
                    process.StandardInput.Flush();
                }
                catch { }

                process.Kill();
                return new ExternalAgentRunResult
                {
                    Ok = false,
                    ErrorCode = cancellationToken.IsCancellationRequested ? "cancelled" : "timeout",
                    ErrorMessage = cancellationToken.IsCancellationRequested ? "ACP execution cancelled." : "ACP execution timed out.",
                };
            }
            finally
            {
                foreach (var tid in ownedTerminals)
                    _ptyManager.KillAndRelease(tid);
            }
        }
    }

    private static async Task HandleSessionUpdateAsync(
        JsonElement p,
        List<string> summaryParts,
        Func<string, ValueTask> onDelta,
        Func<ExternalAgentEvent, ValueTask>? onEvent,
        string? sessionRef)
    {
        if (p.TryGetProperty("update", out var upd) && upd.ValueKind == JsonValueKind.Object)
        {
            var kind = ReadString(upd, "sessionUpdate")?.ToLowerInvariant() ?? string.Empty;
            if (kind == "agent_message_chunk")
            {
                var text = ExtractContentText(upd);
                if (!string.IsNullOrEmpty(text))
                {
                    summaryParts.Add(text);
                    await onDelta(text).ConfigureAwait(false);
                    if (onEvent is not null)
                        await onEvent(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.Delta, Text = text, SessionRef = sessionRef }).ConfigureAwait(false);
                }
                return;
            }
            if (kind is "tool_call" or "tool_call_update")
            {
                var status = ReadString(upd, "status")?.ToLowerInvariant();
                if (onEvent is not null)
                {
                    await onEvent(new ExternalAgentEvent
                    {
                        Kind = status is "completed" or "failed" ? ExternalAgentEventKinds.ToolResult : ExternalAgentEventKinds.ToolCall,
                        Title = ReadString(upd, "title"),
                        SessionRef = sessionRef,
                        Payload = upd.Clone(),
                    }).ConfigureAwait(false);
                }
                return;
            }
            if (onEvent is not null)
            {
                await onEvent(new ExternalAgentEvent
                {
                    Kind = ExternalAgentEventKinds.Progress,
                    SessionRef = sessionRef,
                    Payload = upd.Clone(),
                }).ConfigureAwait(false);
            }
            return;
        }

        var delta = ExtractDeltaText(p);
        if (!string.IsNullOrEmpty(delta))
        {
            summaryParts.Add(delta);
            await onDelta(delta).ConfigureAwait(false);
            if (onEvent is not null)
                await onEvent(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.Delta, Text = delta, SessionRef = sessionRef }).ConfigureAwait(false);
        }
    }

    private static async Task HandlePermissionCallbackAsync(
        JsonElement idProp,
        JsonElement p,
        ExternalAgentRunRequest request,
        Func<JsonObject, Task> writeJson,
        CancellationToken ct)
    {
        var managed = request.OnPermissionRequired is not null;
        var preferredOpt = FindAllowOptionId(p, managed);
        var title = p.ValueKind == JsonValueKind.Object && p.TryGetProperty("toolCall", out var tc) && tc.ValueKind == JsonValueKind.Object
            ? (ReadString(tc, "title") ?? "ACP Permission Request")
            : (ReadString(p, "title") ?? "ACP Permission Request");
        var summary = ReadString(p, "summary") ?? $"ACP agent requested permission for '{title}'.";

        bool approved;
        if (preferredOpt is null)
        {
            approved = false;
        }
        else if (request.OnPermissionRequired is not null)
        {
            var kind = p.TryGetProperty("toolCall", out var call) ? ReadString(call, "kind") : null;
            var risk = kind switch
            {
                "read" => OperationRiskLevel.Read,
                "edit" => OperationRiskLevel.StandardWrite,
                "execute" => OperationRiskLevel.HighRiskShell,
                _ => OperationRiskLevel.AdminConfig,
            };
            approved = await request.OnPermissionRequired(
                new ExternalAgentPermissionRequest(title, summary, risk == OperationRiskLevel.StandardWrite ? "diff_approval" : "tool_approval", p.Clone())
                { Risk = risk }, ct).ConfigureAwait(false);
        }
        else
        {
            var mode = request.PermissionMode?.Trim().ToLowerInvariant().Replace('-', '_') ?? "auto_approve";
            approved = mode is "auto_approve" or "full_access" or "bypass" or "default_low_friction";
        }

        var outcome = approved
            ? new JsonObject { ["outcome"] = "selected", ["optionId"] = preferredOpt }
            : new JsonObject { ["outcome"] = "cancelled" };

        await writeJson(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(idProp.GetRawText()),
            ["result"] = new JsonObject { ["outcome"] = outcome },
        }).ConfigureAwait(false);
    }

    private static async Task AuthorizeCallbackAsync(Func<ExternalAgentPermissionRequest, CancellationToken, Task<bool>> authorize,
        OperationRiskLevel risk, string title, string summary, JsonElement payload, CancellationToken ct)
    {
        var kind = risk == OperationRiskLevel.StandardWrite ? "diff_approval" : "tool_approval";
        var permission = new ExternalAgentPermissionRequest(title, summary, kind, payload) { Risk = risk };
        if (!await authorize(permission, ct).ConfigureAwait(false))
            throw new UnauthorizedAccessException("Permission denied for ACP operation.");
        ct.ThrowIfCancellationRequested();
    }

    // ACP accepts absolute workspace paths. Denv rejects absolute `path` fields,
    // so send only the validated workspace-relative target and proposed content.
    private static Task AuthorizeFileAsync(Func<ExternalAgentPermissionRequest, CancellationToken, Task<bool>> authorize,
        WorkspaceBoundary boundary, string resolved, string? content, CancellationToken ct)
    {
        var relative = boundary.ToRelativePath(resolved);
        var payload = new JsonObject { ["path"] = relative };
        if (content is not null) payload["content"] = content;
        return AuthorizeCallbackAsync(authorize,
            content is null ? OperationRiskLevel.Read : OperationRiskLevel.StandardWrite,
            content is null ? "Read workspace file" : "Write workspace file", relative,
            JsonElement.Parse(payload.ToJsonString()), ct);
    }

    private static async Task HandleFsReadAsync(
        JsonElement idProp,
        JsonElement p,
        ExternalAgentRunRequest request,
        WorkspaceBoundary boundary,
        Func<JsonObject, Task> writeJson,
        CancellationToken ct)
    {
        try
        {
            var rawPath = ReadString(p, "path");
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                await WriteErrorAsync(idProp, -32602, "Missing required 'path'.", writeJson).ConfigureAwait(false);
                return;
            }
            var resolved = boundary.ResolvePath(rawPath, writable: false);
            if (request.OnPermissionRequired is not null)
            {
                await AuthorizeFileAsync(request.OnPermissionRequired, boundary, resolved, null, ct).ConfigureAwait(false);
                resolved = boundary.ResolvePath(rawPath, writable: false);
            }
            if (!File.Exists(resolved))
            {
                await WriteErrorAsync(idProp, -32004, $"File not found: '{rawPath}'.", writeJson).ConfigureAwait(false);
                return;
            }
            var lines = await File.ReadAllLinesAsync(resolved, ct).ConfigureAwait(false);
            var startLine = Math.Max(1, ReadInt(p, "line") ?? 1);
            var limit = ReadInt(p, "limit");
            var slice = limit is > 0 ? lines.Skip(startLine - 1).Take(limit.Value) : lines.Skip(startLine - 1);
            await writeJson(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(idProp.GetRawText()),
                ["result"] = new JsonObject { ["content"] = string.Join('\n', slice) },
            }).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException ex)
        {
            await WriteErrorAsync(idProp, -32001, ex.Message, writeJson).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await WriteErrorAsync(idProp, -32000, ex.Message, writeJson).ConfigureAwait(false);
        }
    }

    private static async Task HandleFsWriteAsync(
        JsonElement idProp,
        JsonElement p,
        ExternalAgentRunRequest request,
        WorkspaceBoundary boundary,
        Func<JsonObject, Task> writeJson,
        CancellationToken ct)
    {
        try
        {
            var rawPath = ReadString(p, "path");
            var content = ReadString(p, "content") ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawPath))
            {
                await WriteErrorAsync(idProp, -32602, "Missing required 'path'.", writeJson).ConfigureAwait(false);
                return;
            }
            var resolved = boundary.ResolvePath(rawPath, writable: true);
            if (request.OnPermissionRequired is not null)
            {
                await AuthorizeFileAsync(request.OnPermissionRequired, boundary, resolved, content, ct).ConfigureAwait(false);
                resolved = boundary.ResolvePath(rawPath, writable: true);
            }
            var dir = Path.GetDirectoryName(resolved);
            if (!string.IsNullOrEmpty(dir))
            {
                _ = boundary.ResolvePath(dir, writable: true);
                Directory.CreateDirectory(dir);
            }
            await File.WriteAllTextAsync(resolved, content, new UTF8Encoding(false), ct).ConfigureAwait(false);
            await writeJson(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(idProp.GetRawText()),
                ["result"] = new JsonObject(),
            }).ConfigureAwait(false);
        }
        catch (UnauthorizedAccessException ex)
        {
            await WriteErrorAsync(idProp, -32001, ex.Message, writeJson).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await WriteErrorAsync(idProp, -32000, ex.Message, writeJson).ConfigureAwait(false);
        }
    }

    private async Task HandleTerminalCallbackAsync(
        string method,
        JsonElement idProp,
        JsonElement p,
        ExternalAgentRunRequest request,
        WorkspaceBoundary boundary,
        HashSet<string> ownedTerminals,
        Func<JsonObject, Task> writeJson,
        CancellationToken ct)
    {
        try
        {
            if (!method.Equals("terminal/create", StringComparison.OrdinalIgnoreCase)
                && !ownedTerminals.Contains(ReadString(p, "terminalId") ?? string.Empty))
                throw new UnauthorizedAccessException("Terminal does not belong to this ACP session.");
            switch (method.ToLowerInvariant())
            {
                case "terminal/create":
                {
                    var command = ReadString(p, "command");
                    if (string.IsNullOrWhiteSpace(command))
                    {
                        await WriteErrorAsync(idProp, -32602, "Missing required 'command'.", writeJson).ConfigureAwait(false);
                        return;
                    }
                    var rawCwd = ReadString(p, "cwd") ?? ".";
                    var cwd = boundary.ResolveDirectory(rawCwd, writable: false);
                    var args = new List<string>();
                    if (p.TryGetProperty("args", out var argsEl) && argsEl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var a in argsEl.EnumerateArray())
                            if (a.ValueKind == JsonValueKind.String) args.Add(a.GetString() ?? string.Empty);
                    }
                    if (request.OnPermissionRequired is not null)
                    {
                        await AuthorizeCallbackAsync(request.OnPermissionRequired, OperationRiskLevel.HighRiskShell, "Run terminal command", command, p.Clone(), ct).ConfigureAwait(false);
                        cwd = boundary.ResolveDirectory(rawCwd, writable: false);
                    }
                    var (tid, _) = _ptyManager.StartSession(new PtyStartRequest(command, args, cwd));
                    ownedTerminals.Add(tid);
                    await writeJson(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = JsonNode.Parse(idProp.GetRawText()),
                        ["result"] = new JsonObject { ["terminalId"] = tid },
                    }).ConfigureAwait(false);
                    return;
                }
                case "terminal/output":
                {
                    var tid = ReadString(p, "terminalId") ?? string.Empty;
                    var snap = _ptyManager.Read(tid, consumeUnread: false);
                    var res = new JsonObject
                    {
                        ["output"] = snap.Output,
                        ["truncated"] = snap.Truncated,
                    };
                    if (snap.HasExited && snap.ExitCode.HasValue)
                        res["exitStatus"] = new JsonObject { ["exitCode"] = snap.ExitCode.Value };
                    await writeJson(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = JsonNode.Parse(idProp.GetRawText()),
                        ["result"] = res,
                    }).ConfigureAwait(false);
                    return;
                }
                case "terminal/wait_for_exit":
                {
                    var tid = ReadString(p, "terminalId") ?? string.Empty;
                    var code = await _ptyManager.WaitForExitAsync(tid, TimeSpan.FromMinutes(5), ct).ConfigureAwait(false);
                    await writeJson(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = JsonNode.Parse(idProp.GetRawText()),
                        ["result"] = new JsonObject { ["exitCode"] = code },
                    }).ConfigureAwait(false);
                    return;
                }
                case "terminal/kill":
                {
                    var tid = ReadString(p, "terminalId") ?? string.Empty;
                    _ptyManager.KillOnly(tid);
                    await writeJson(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = JsonNode.Parse(idProp.GetRawText()),
                        ["result"] = new JsonObject(),
                    }).ConfigureAwait(false);
                    return;
                }
                case "terminal/release":
                {
                    var tid = ReadString(p, "terminalId") ?? string.Empty;
                    ownedTerminals.Remove(tid);
                    _ptyManager.KillAndRelease(tid);
                    await writeJson(new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = JsonNode.Parse(idProp.GetRawText()),
                        ["result"] = new JsonObject(),
                    }).ConfigureAwait(false);
                    return;
                }
                default:
                    await WriteErrorAsync(idProp, -32601, $"Unsupported terminal method '{method}'.", writeJson).ConfigureAwait(false);
                    return;
            }
        }
        catch (UnauthorizedAccessException ex)
        {
            await WriteErrorAsync(idProp, -32001, ex.Message, writeJson).ConfigureAwait(false);
        }
        catch (KeyNotFoundException ex)
        {
            await WriteErrorAsync(idProp, -32004, ex.Message, writeJson).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await WriteErrorAsync(idProp, -32000, ex.Message, writeJson).ConfigureAwait(false);
        }
    }

    private static Task WriteErrorAsync(JsonElement idProp, int code, string message, Func<JsonObject, Task> writeJson) =>
        writeJson(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = JsonNode.Parse(idProp.GetRawText()),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        });

    private static string? FindAllowOptionId(JsonElement p, bool managed)
    {
        if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("options", out var opts) || opts.ValueKind != JsonValueKind.Array)
            return null;
        string? fallback = null;
        foreach (var o in opts.EnumerateArray())
        {
            var id = ReadString(o, "optionId") ?? ReadString(o, "id");
            var kind = ReadString(o, "kind")?.ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(id)) continue;
            if (kind == "allow_once") return id;
            // A dispatch-scoped Denv approval must not grant permanent trust.
            if (!managed && kind == "allow_always") fallback ??= id;
        }
        return fallback;
    }

    private static string? ExtractContentText(JsonElement el)
    {
        if (el.TryGetProperty("content", out var c))
        {
            if (c.ValueKind == JsonValueKind.String) return c.GetString();
            if (c.ValueKind == JsonValueKind.Object) return ReadString(c, "text");
        }
        return null;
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

    private static string? ReadString(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;

    private static int? ReadInt(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var v)
            ? v
            : null;
}
