using System.Text;
using System.Text.Json;
using TinadecTerminal.Probe;

namespace TinadecTerminal.ExternalAgents;

/// <summary>
/// Built-in stdio bridge adapter for local external Agent CLIs
/// (Antigravity `agy`, Claude Code, Codex, OpenCode, Gemini CLI, Cursor CLI, GitHub Copilot CLI).
/// Reuses the machine's existing CLI authentication (zero extra LLM key in Hand/Bridge profile)
/// while stripping Tinadec node tokens from the child environment, parsing vendor NDJSON stream-json
/// events, and capturing real external session IDs for multi-turn session resumption.
/// </summary>
public sealed class CliProcessAdapter : IExternalAgentAdapter
{
    private readonly string _command;
    private readonly Func<ExternalAgentRunRequest, IReadOnlyList<string>> _buildArgs;
    private readonly ICommandRunner _commandRunner;
    private readonly IStdioProcessFactory _processFactory;

    public CliProcessAdapter(
        string agentId,
        string displayName,
        string command,
        IReadOnlyList<string> capabilities,
        Func<ExternalAgentRunRequest, IReadOnlyList<string>> buildArgs,
        ICommandRunner? commandRunner = null,
        IStdioProcessFactory? processFactory = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentException.ThrowIfNullOrWhiteSpace(command);

        AgentId = agentId;
        DisplayName = displayName;
        _command = command;
        Capabilities = capabilities;
        _buildArgs = buildArgs;
        _commandRunner = commandRunner ?? new ProcessCommandRunner();
        _processFactory = processFactory ?? new SystemStdioProcessFactory();
    }

    public string AgentId { get; }
    public string AdapterKind => "cli_stdio";
    public string DisplayName { get; }
    public IReadOnlyList<string> Capabilities { get; }

    public IReadOnlyList<string> BuildCommandArguments(ExternalAgentRunRequest request) => _buildArgs(request);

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
        if (string.IsNullOrWhiteSpace(request.Prompt))
        {
            return new ExternalAgentRunResult
            {
                Ok = false,
                ErrorCode = "empty_prompt",
                ErrorMessage = "Prompt must not be empty.",
            };
        }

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
        var args = _buildArgs(request);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(request.Timeout);

        IStdioProcess process;
        try
        {
            process = _processFactory.Start(
                _command,
                args,
                request.WorkingDirectory,
                new Dictionary<string, string?>
                {
                    ["TINADEC_NODE_TOKEN"] = null,
                    ["DENV_NODE_TOKEN"] = null,
                    ["TINADEC_HOST_CONTROL"] = null,
                    ["TINADEC_DENV_TOKEN"] = null,
                });
        }
        catch (Exception ex)
        {
            return new ExternalAgentRunResult
            {
                Ok = false,
                ErrorCode = "cli_launch_failed",
                ErrorMessage = ex.Message,
            };
        }

        await using (process)
        {
            try
            {
                process.StandardInput.Close();
                var output = new StringBuilder();
                string? discoveredSessionRef = request.SessionRef;
                string? finalResultText = null;
                var sawAnyJsonLine = false;

                while (!cts.Token.IsCancellationRequested)
                {
                    var line = await process.StandardOutput.ReadLineAsync(cts.Token).ConfigureAwait(false);
                    if (line is null) break;

                    if (TryHandleStructuredLine(line, request.OnEvent, onDelta, output, ref discoveredSessionRef, ref finalResultText, out var emitTask))
                    {
                        sawAnyJsonLine = true;
                        if (emitTask is not null)
                            await emitTask.ConfigureAwait(false);
                        continue;
                    }

                    // Plain-text fallback (preserve exact text when CLI outputs plain text rather than NDJSON)
                    var plainChunk = sawAnyJsonLine ? line + "\n" : (output.Length > 0 ? "\n" + line : line);
                    if (output.Length < 131_072)
                        output.Append(plainChunk);
                    await onDelta(plainChunk).ConfigureAwait(false);
                    if (request.OnEvent is not null)
                        await request.OnEvent(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.Delta, Text = plainChunk, SessionRef = discoveredSessionRef }).ConfigureAwait(false);
                }

                var stderr = await process.StandardError.ReadToEndAsync(cts.Token).ConfigureAwait(false);
                var exitCode = await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);

                var summary = !string.IsNullOrWhiteSpace(finalResultText) && output.Length == 0
                    ? finalResultText.Trim()
                    : output.ToString().Trim();

                if (exitCode != 0)
                {
                    return new ExternalAgentRunResult
                    {
                        Ok = false,
                        Summary = summary,
                        SessionRef = discoveredSessionRef,
                        ErrorCode = "cli_nonzero_exit",
                        ErrorMessage = string.IsNullOrWhiteSpace(stderr)
                            ? $"{DisplayName} exited with code {exitCode}."
                            : stderr.Trim(),
                    };
                }

                return new ExternalAgentRunResult
                {
                    Ok = true,
                    Summary = summary,
                    SessionRef = discoveredSessionRef,
                };
            }
            catch (OperationCanceledException)
            {
                process.Kill();
                return new ExternalAgentRunResult
                {
                    Ok = false,
                    ErrorCode = cancellationToken.IsCancellationRequested ? "cancelled" : "timeout",
                    ErrorMessage = cancellationToken.IsCancellationRequested
                        ? $"{DisplayName} execution cancelled."
                        : $"{DisplayName} execution timed out.",
                };
            }
        }
    }

    private static bool TryHandleStructuredLine(
        string line,
        Func<ExternalAgentEvent, ValueTask>? onEvent,
        Func<string, ValueTask> onDelta,
        StringBuilder output,
        ref string? sessionRef,
        ref string? finalResultText,
        out Task? pendingEmit)
    {
        pendingEmit = null;
        var trimmed = line.Trim();
        if (trimmed.Length < 2 || trimmed[0] != '{')
            return false;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            // Capture real external session/thread/conversation ID from any vendor
            var sid = ReadStr(root, "session_id")
                ?? ReadStr(root, "thread_id")
                ?? ReadStr(root, "conversation_id")
                ?? ReadStr(root, "sessionId")
                ?? ReadStr(root, "sessionID");
            if (string.IsNullOrWhiteSpace(sid)
                && root.TryGetProperty("data", out var dataSession)
                && dataSession.ValueKind == JsonValueKind.Object)
            {
                sid = ReadStr(dataSession, "sessionId") ?? ReadStr(dataSession, "session_id") ?? ReadStr(dataSession, "conversation_id");
            }
            if (!string.IsNullOrWhiteSpace(sid))
                sessionRef = sid.Trim();

            var toEmit = new List<ExternalAgentEvent>();
            var deltas = new List<string>();

            // 1. Antigravity (`agy --output-format stream-json`) step updates (no top-level "type")
            if (!root.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
            {
                if (!root.TryGetProperty("text_delta", out _)
                    && !root.TryGetProperty("tool_info", out _)
                    && !root.TryGetProperty("step_type", out _)
                    && !root.TryGetProperty("conversation_id", out _))
                {
                    return false;
                }

                var td = ReadStr(root, "text_delta");
                if (!string.IsNullOrEmpty(td))
                {
                    deltas.Add(td);
                    toEmit.Add(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.Delta, Text = td, SessionRef = sessionRef });
                }
                if (root.TryGetProperty("tool_info", out var ti) && ti.ValueKind == JsonValueKind.Object)
                {
                    var isResult = ti.TryGetProperty("output", out _) || ti.TryGetProperty("error", out _);
                    toEmit.Add(new ExternalAgentEvent
                    {
                        Kind = isResult ? ExternalAgentEventKinds.ToolResult : ExternalAgentEventKinds.ToolCall,
                        Title = ReadStr(ti, "name") ?? ReadStr(root, "tool_name"),
                        SessionRef = sessionRef,
                        Payload = root.Clone(),
                    });
                }
                else if (string.IsNullOrEmpty(td))
                {
                    toEmit.Add(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.Progress, SessionRef = sessionRef, Payload = root.Clone() });
                }

                pendingEmit = EmitBatchAsync(deltas, toEmit, output, onDelta, onEvent);
                return true;
            }

            var type = typeEl.GetString()?.Trim().ToLowerInvariant() ?? string.Empty;
            switch (type)
            {
                case "system" or "init" or "thread.started" or "session.start" or "step_start" or "step_finish" or "turn.started" or "turn.completed":
                    toEmit.Add(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.Progress, SessionRef = sessionRef, Payload = root.Clone() });
                    break;

                case "delta" or "assistant" or "text" or "message":
                {
                    if (string.Equals(ReadStr(root, "role"), "user", StringComparison.OrdinalIgnoreCase))
                        break;

                    if (root.TryGetProperty("message", out var msgEl)
                        && msgEl.ValueKind == JsonValueKind.Object
                        && msgEl.TryGetProperty("content", out var contentArr)
                        && contentArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var block in contentArr.EnumerateArray())
                        {
                            if (block.ValueKind != JsonValueKind.Object) continue;
                            var bt = ReadStr(block, "type")?.ToLowerInvariant();
                            if (bt == "text")
                            {
                                var t = ReadStr(block, "text");
                                if (!string.IsNullOrEmpty(t))
                                {
                                    deltas.Add(t);
                                    toEmit.Add(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.Delta, Text = t, SessionRef = sessionRef });
                                }
                            }
                            else if (bt == "tool_use")
                            {
                                toEmit.Add(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.ToolCall, Title = ReadStr(block, "name"), SessionRef = sessionRef, Payload = block.Clone() });
                            }
                        }
                    }
                    else if (root.TryGetProperty("part", out var partEl) && partEl.ValueKind == JsonValueKind.Object)
                    {
                        var pt = ReadStr(partEl, "text");
                        if (!string.IsNullOrEmpty(pt))
                        {
                            deltas.Add(pt);
                            toEmit.Add(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.Delta, Text = pt, SessionRef = sessionRef });
                        }
                    }
                    else
                    {
                        var t = ReadStr(root, "delta") ?? ReadStr(root, "text") ?? ReadStr(root, "content");
                        if (!string.IsNullOrEmpty(t))
                        {
                            deltas.Add(t);
                            toEmit.Add(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.Delta, Text = t, SessionRef = sessionRef });
                        }
                    }
                    break;
                }

                case "content_block_delta":
                {
                    if (root.TryGetProperty("delta", out var dObj) && dObj.ValueKind == JsonValueKind.Object)
                    {
                        var t = ReadStr(dObj, "text");
                        if (!string.IsNullOrEmpty(t))
                        {
                            deltas.Add(t);
                            toEmit.Add(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.Delta, Text = t, SessionRef = sessionRef });
                        }
                    }
                    break;
                }

                case "assistant.message_delta" or "assistant.message":
                {
                    if (root.TryGetProperty("data", out var dataEl) && dataEl.ValueKind == JsonValueKind.Object)
                    {
                        var t = ReadStr(dataEl, "deltaContent") ?? ReadStr(dataEl, "content");
                        if (!string.IsNullOrEmpty(t))
                        {
                            deltas.Add(t);
                            toEmit.Add(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.Delta, Text = t, SessionRef = sessionRef });
                        }
                    }
                    break;
                }

                case "item.started" or "item.completed":
                {
                    if (root.TryGetProperty("item", out var itemEl) && itemEl.ValueKind == JsonValueKind.Object)
                    {
                        var itemType = ReadStr(itemEl, "type")?.ToLowerInvariant();
                        if (itemType == "agent_message" && type == "item.completed")
                        {
                            var t = ReadStr(itemEl, "text");
                            if (!string.IsNullOrEmpty(t))
                            {
                                deltas.Add(t);
                                toEmit.Add(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.Delta, Text = t, SessionRef = sessionRef });
                            }
                        }
                        else if (itemType == "command_execution")
                        {
                            toEmit.Add(new ExternalAgentEvent
                            {
                                Kind = type == "item.completed" ? ExternalAgentEventKinds.ToolResult : ExternalAgentEventKinds.ToolCall,
                                Title = "command_execution",
                                SessionRef = sessionRef,
                                Payload = itemEl.Clone(),
                            });
                        }
                        else if (itemType == "file_change")
                        {
                            toEmit.Add(new ExternalAgentEvent
                            {
                                Kind = type == "item.completed" ? ExternalAgentEventKinds.ToolResult : ExternalAgentEventKinds.ToolCall,
                                Title = "file_change",
                                SessionRef = sessionRef,
                                Payload = itemEl.Clone(),
                            });
                            if (type == "item.completed" && itemEl.TryGetProperty("changes", out var chArr) && chArr.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var ch in chArr.EnumerateArray())
                                {
                                    var path = ReadStr(ch, "path");
                                    if (!string.IsNullOrWhiteSpace(path))
                                    {
                                        toEmit.Add(new ExternalAgentEvent
                                        {
                                            Kind = ExternalAgentEventKinds.Artifact,
                                            ArtifactKind = "file",
                                            Title = Path.GetFileName(path),
                                            ArtifactUri = path,
                                            SessionRef = sessionRef,
                                        });
                                    }
                                }
                            }
                        }
                        else
                        {
                            toEmit.Add(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.Progress, SessionRef = sessionRef, Payload = itemEl.Clone() });
                        }
                    }
                    break;
                }

                case "result":
                {
                    var rt = ReadStr(root, "result") ?? ReadStr(root, "response");
                    if (!string.IsNullOrEmpty(rt))
                    {
                        finalResultText = rt;
                        if (output.Length == 0)
                        {
                            deltas.Add(rt);
                            toEmit.Add(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.Delta, Text = rt, SessionRef = sessionRef });
                        }
                    }
                    toEmit.Add(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.Progress, SessionRef = sessionRef, Payload = root.Clone() });
                    break;
                }

                case "tool_call" or "tool_use":
                    toEmit.Add(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.ToolCall, Title = ReadStr(root, "name"), SessionRef = sessionRef, Payload = root.Clone() });
                    break;

                case "tool_result" or "tool.execution_complete":
                    toEmit.Add(new ExternalAgentEvent { Kind = ExternalAgentEventKinds.ToolResult, SessionRef = sessionRef, Payload = root.Clone() });
                    break;

                case "artifact":
                    toEmit.Add(new ExternalAgentEvent
                    {
                        Kind = ExternalAgentEventKinds.Artifact,
                        ArtifactKind = ReadStr(root, "kind") ?? "file",
                        Title = ReadStr(root, "title") ?? "artifact",
                        ArtifactUri = ReadStr(root, "uri_or_blob_id") ?? ReadStr(root, "path") ?? string.Empty,
                        SessionRef = sessionRef,
                    });
                    break;

                default:
                    return false;
            }

            pendingEmit = EmitBatchAsync(deltas, toEmit, output, onDelta, onEvent);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task EmitBatchAsync(
        List<string> deltas,
        List<ExternalAgentEvent> events,
        StringBuilder output,
        Func<string, ValueTask> onDelta,
        Func<ExternalAgentEvent, ValueTask>? onEvent)
    {
        foreach (var d in deltas)
        {
            if (output.Length < 131_072)
                output.Append(d);
            await onDelta(d).ConfigureAwait(false);
        }

        if (onEvent is not null)
        {
            foreach (var evt in events)
                await onEvent(evt).ConfigureAwait(false);
        }
    }

    private static string? ReadStr(JsonElement el, string name) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String
            ? p.GetString()
            : null;

    // A Denv decision for a standard write cannot authorize a vendor's blanket bypass
    // (which can also cover shell/admin actions). Preserve the direct CLI defaults only.
    private static bool IsUnmanagedLocalRun(ExternalAgentRunRequest request) =>
        request.OnPermissionRequired is null && request.PermissionMode is null;

    public static CliProcessAdapter CreateAntigravity(ICommandRunner? runner = null, IStdioProcessFactory? factory = null) =>
        new(
            agentId: "antigravity",
            displayName: "Antigravity CLI",
            command: "agy",
            capabilities: ["code_edit", "shell", "streaming", "session_resume", "multimodal"],
            buildArgs: req =>
            {
                var args = new List<string> { "-p", req.Prompt, "--output-format", "stream-json" };
                if (IsUnmanagedLocalRun(req)) args.Add("--dangerously-skip-permissions");
                if (!string.IsNullOrWhiteSpace(req.SessionRef))
                {
                    args.Add("--conversation");
                    args.Add(req.SessionRef);
                }
                return args;
            },
            commandRunner: runner,
            processFactory: factory);

    public static CliProcessAdapter CreateClaudeCode(ICommandRunner? runner = null, IStdioProcessFactory? factory = null) =>
        new(
            agentId: "claude_code",
            displayName: "Claude Code",
            command: "claude",
            capabilities: ["code_edit", "shell", "mcp", "streaming", "session_resume"],
            buildArgs: req =>
            {
                var args = new List<string> { "-p", req.Prompt, "--output-format", "stream-json", "--verbose" };
                if (!string.IsNullOrWhiteSpace(req.SessionRef))
                {
                    args.Add("--resume");
                    args.Add(req.SessionRef);
                }
                return args;
            },
            commandRunner: runner,
            processFactory: factory);

    public static CliProcessAdapter CreateCodex(ICommandRunner? runner = null, IStdioProcessFactory? factory = null) =>
        new(
            agentId: "codex",
            displayName: "Codex CLI",
            command: "codex",
            capabilities: ["code_edit", "shell", "sandbox", "streaming", "session_resume"],
            buildArgs: req => !string.IsNullOrWhiteSpace(req.SessionRef)
                ? ["exec", "resume", "--json", req.SessionRef, req.Prompt]
                : ["exec", "--json", "--cd", req.WorkingDirectory, req.Prompt],
            commandRunner: runner,
            processFactory: factory);

    public static CliProcessAdapter CreateOpenCode(ICommandRunner? runner = null, IStdioProcessFactory? factory = null) =>
        new(
            agentId: "opencode",
            displayName: "OpenCode",
            command: "opencode",
            capabilities: ["code_edit", "shell", "acp", "streaming", "session_resume"],
            buildArgs: req =>
            {
                var args = new List<string> { "run", "--format", "json" };
                if (!string.IsNullOrWhiteSpace(req.SessionRef))
                {
                    args.Add("-s");
                    args.Add(req.SessionRef);
                }
                args.Add(req.Prompt);
                return args;
            },
            commandRunner: runner,
            processFactory: factory);

    public static CliProcessAdapter CreateGemini(ICommandRunner? runner = null, IStdioProcessFactory? factory = null) =>
        new(
            agentId: "gemini",
            displayName: "Gemini CLI",
            command: "gemini",
            capabilities: ["code_edit", "shell", "streaming", "session_resume"],
            buildArgs: req =>
            {
                var args = new List<string> { "-p", req.Prompt, "-o", "stream-json" };
                if (!string.IsNullOrWhiteSpace(req.SessionRef))
                {
                    args.Add("-r");
                    args.Add(req.SessionRef);
                }
                return args;
            },
            commandRunner: runner,
            processFactory: factory);

    public static CliProcessAdapter CreateCursor(ICommandRunner? runner = null, IStdioProcessFactory? factory = null) =>
        new(
            agentId: "cursor",
            displayName: "Cursor Agent CLI",
            command: "cursor-agent",
            capabilities: ["code_edit", "shell", "streaming", "session_resume"],
            buildArgs: req =>
            {
                var args = new List<string> { "-p", "--output-format", "stream-json" };
                if (IsUnmanagedLocalRun(req)) args.Add("--force");
                if (!string.IsNullOrWhiteSpace(req.SessionRef))
                {
                    args.Add("--resume");
                    args.Add(req.SessionRef);
                }
                args.Add(req.Prompt);
                return args;
            },
            commandRunner: runner,
            processFactory: factory);

    public static CliProcessAdapter CreateCopilot(ICommandRunner? runner = null, IStdioProcessFactory? factory = null) =>
        new(
            agentId: "copilot",
            displayName: "GitHub Copilot CLI",
            command: "copilot",
            capabilities: ["code_edit", "shell", "streaming", "session_resume"],
            buildArgs: req =>
            {
                var args = new List<string> { "--output-format", "json" };
                if (IsUnmanagedLocalRun(req))
                {
                    args.Add("--allow-all");
                    args.Add("--no-ask-user");
                }
                if (!string.IsNullOrWhiteSpace(req.SessionRef))
                {
                    args.Add("--resume");
                    args.Add(req.SessionRef);
                }
                args.Add("-p");
                args.Add(req.Prompt);
                return args;
            },
            commandRunner: runner,
            processFactory: factory);
}
