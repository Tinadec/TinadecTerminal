#if TINADEC_FULL_PROFILE
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using TinadecTerminal.Bus;
using TinadecTerminal.Security;
using TinadecTerminal.Tools;

namespace TinadecTerminal.Full;

public enum ModelApiProvider
{
    OpenAiCompatible,
    Anthropic,
}

public sealed record ModelEndpointConfig(
    ModelApiProvider Provider,
    string BaseUrl,
    string ApiKey,
    string Model);

public sealed record LocalGateRequest(
    string ToolName,
    string MappedToolId,
    string ArgumentsSummary,
    string Reason);

/// <summary>
/// Path B: Direct OpenAI/Anthropic-compatible HTTP model multi-turn tool-calling loop.
/// Exposes SandboxedToolHost tools (read_file, write_file, list_directory, search, run_command,
/// git_status, git_diff) gated by GatePolicyEvaluator &amp; WorkMode safety rules, emitting live
/// streaming step/tool/gate/assistant deltas. 100% AOT-safe via source-generated FullJsonContext.
/// </summary>
public sealed class ModelToolLoopRunner
{
    public const int DefaultMaxTurns = 8;

    private readonly SandboxedToolHost _toolHost;
    private readonly HttpClient _httpClient;
    private readonly Func<string, string?> _envReader;
    private readonly HeadlessCoreOptions _options;

    public ModelToolLoopRunner(
        SandboxedToolHost toolHost,
        HttpClient? httpClient = null,
        Func<string, string?>? envReader = null,
        HeadlessCoreOptions? options = null)
    {
        _toolHost = toolHost ?? throw new ArgumentNullException(nameof(toolHost));
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        _envReader = envReader ?? Environment.GetEnvironmentVariable;
        _options = options ?? new HeadlessCoreOptions();
    }

    public ModelEndpointConfig? TryResolveConfig()
    {
        var explicitKey = _options.ApiKey;
        var tinadecKey = _envReader("TINADEC_API_KEY");
        var openAiKey = _envReader("OPENAI_API_KEY");
        var anthropicKey = _envReader("ANTHROPIC_API_KEY");

        var rawKey = FirstNonEmpty(explicitKey, tinadecKey, openAiKey, anthropicKey);
        if (string.IsNullOrWhiteSpace(rawKey))
            return null;

        var providerHint = FirstNonEmpty(_options.ApiProvider, _envReader("TINADEC_API_PROVIDER"));
        var rawBase = FirstNonEmpty(
            _options.ApiBaseUrl,
            _envReader("TINADEC_API_BASE"),
            _envReader("OPENAI_BASE_URL"),
            _envReader("ANTHROPIC_BASE_URL"));

        var isAnthropic =
            string.Equals(providerHint, "anthropic", StringComparison.OrdinalIgnoreCase)
            || (string.IsNullOrWhiteSpace(providerHint)
                && string.IsNullOrWhiteSpace(explicitKey)
                && string.IsNullOrWhiteSpace(tinadecKey)
                && string.IsNullOrWhiteSpace(openAiKey)
                && !string.IsNullOrWhiteSpace(anthropicKey))
            || (!string.IsNullOrWhiteSpace(rawBase)
                && rawBase.Contains("anthropic.com", StringComparison.OrdinalIgnoreCase));

        var provider = isAnthropic ? ModelApiProvider.Anthropic : ModelApiProvider.OpenAiCompatible;
        var baseUrl = string.IsNullOrWhiteSpace(rawBase)
            ? (isAnthropic ? "https://api.anthropic.com/v1" : "https://api.openai.com/v1")
            : rawBase.Trim().TrimEnd('/');

        var model = FirstNonEmpty(
            _options.Model,
            _envReader("TINADEC_MODEL"),
            isAnthropic ? _envReader("ANTHROPIC_MODEL") : _envReader("OPENAI_MODEL"))
            ?? (isAnthropic ? "claude-3-5-sonnet-latest" : "gpt-4o-mini");

        SecurityGuards.EnsureNoTokenInUrlQuery(baseUrl);
        var validatedKey = SecurityGuards.ValidateBearerToken(rawKey.Trim(), "api_key");

        return new ModelEndpointConfig(provider, baseUrl, validatedKey, model);
    }

    public Task<LocalModeExecutionResult> RunAsync(
        ModelEndpointConfig config,
        string workspaceId,
        string workspaceRoot,
        WorkMode mode,
        string prompt,
        string sessionId,
        PrincipalRole callerRole,
        GatePolicyEvaluator? policyEvaluator,
        Func<LocalGateRequest, CancellationToken, Task<bool>>? onGateRequired,
        Func<string, ValueTask> onDelta,
        CancellationToken cancellationToken = default)
    {
        return config.Provider == ModelApiProvider.Anthropic
            ? RunAnthropicLoopAsync(config, workspaceId, workspaceRoot, mode, prompt, sessionId, callerRole, policyEvaluator, onGateRequired, onDelta, cancellationToken)
            : RunOpenAiLoopAsync(config, workspaceId, workspaceRoot, mode, prompt, sessionId, callerRole, policyEvaluator, onGateRequired, onDelta, cancellationToken);
    }

    private async Task<LocalModeExecutionResult> RunOpenAiLoopAsync(
        ModelEndpointConfig config,
        string workspaceId,
        string workspaceRoot,
        WorkMode mode,
        string prompt,
        string sessionId,
        PrincipalRole callerRole,
        GatePolicyEvaluator? policyEvaluator,
        Func<LocalGateRequest, CancellationToken, Task<bool>>? onGateRequired,
        Func<string, ValueTask> onDelta,
        CancellationToken ct)
    {
        var output = new StringBuilder();
        var maxTurns = Math.Clamp(_options.MaxToolTurns, 1, 20);
        var url = config.BaseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? config.BaseUrl
            : config.BaseUrl + "/chat/completions";

        var messages = new List<OpenAiChatMessageDto>
        {
            new() { Role = "system", Content = BuildSystemPrompt(mode, workspaceRoot) },
            new() { Role = "user", Content = prompt },
        };
        var tools = BuildOpenAiToolDefinitions(mode);

        for (var turn = 1; turn <= maxTurns; turn++)
        {
            ct.ThrowIfCancellationRequested();

            var reqDto = new OpenAiChatRequestDto
            {
                Model = config.Model,
                Messages = messages,
                Tools = tools,
                ToolChoice = "auto",
                Stream = false,
            };

            using var httpReq = new HttpRequestMessage(HttpMethod.Post, url);
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.ApiKey);
            httpReq.Content = new StringContent(
                JsonSerializer.Serialize(reqDto, FullJsonContext.Default.OpenAiChatRequestDto),
                Encoding.UTF8,
                "application/json");

            using var resp = await _httpClient.SendAsync(httpReq, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new LocalModeExecutionResult(
                    false,
                    output.ToString(),
                    sessionId,
                    "model_http_error",
                    $"Model endpoint returned {(int)resp.StatusCode}: {body}");
            }

            OpenAiChatResponseDto? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize(body, FullJsonContext.Default.OpenAiChatResponseDto);
            }
            catch (JsonException ex)
            {
                return new LocalModeExecutionResult(false, output.ToString(), sessionId, "model_invalid_json", ex.Message);
            }

            if (parsed?.Error is { Message: not null } apiErr)
                return new LocalModeExecutionResult(false, output.ToString(), sessionId, "model_api_error", apiErr.Message);

            var assistantMsg = parsed?.Choices?.FirstOrDefault()?.Message;
            if (assistantMsg is null)
                return new LocalModeExecutionResult(false, output.ToString(), sessionId, "model_empty_response", "Model response contained no choices.");

            messages.Add(assistantMsg);

            if (!string.IsNullOrWhiteSpace(assistantMsg.Content))
            {
                var chunk = output.Length > 0 && !output.ToString().EndsWith('\n')
                    ? "\n" + assistantMsg.Content
                    : assistantMsg.Content;
                output.Append(chunk);
                await onDelta(chunk).ConfigureAwait(false);
            }

            if (assistantMsg.ToolCalls is not { Count: > 0 })
            {
                return new LocalModeExecutionResult(true, output.ToString(), sessionId);
            }

            foreach (var call in assistantMsg.ToolCalls)
            {
                var callId = string.IsNullOrWhiteSpace(call.Id) ? $"call_{turn}_{Guid.NewGuid():N}"[..16] : call.Id;
                var toolName = call.Function?.Name?.Trim() ?? string.Empty;
                var rawArgs = string.IsNullOrWhiteSpace(call.Function?.Arguments) ? "{}" : call.Function.Arguments;

                var toolResultText = await ExecuteModelToolCallAsync(
                    turn,
                    toolName,
                    rawArgs,
                    workspaceId,
                    mode,
                    callerRole,
                    policyEvaluator,
                    onGateRequired,
                    output,
                    onDelta,
                    ct).ConfigureAwait(false);

                messages.Add(new OpenAiChatMessageDto
                {
                    Role = "tool",
                    ToolCallId = callId,
                    Name = toolName,
                    Content = toolResultText,
                });
            }
        }

        var limitNotice = $"\n[step:limit] Reached maximum tool loop turns ({maxTurns}).";
        output.Append(limitNotice);
        await onDelta(limitNotice).ConfigureAwait(false);
        return new LocalModeExecutionResult(true, output.ToString(), sessionId);
    }

    private async Task<LocalModeExecutionResult> RunAnthropicLoopAsync(
        ModelEndpointConfig config,
        string workspaceId,
        string workspaceRoot,
        WorkMode mode,
        string prompt,
        string sessionId,
        PrincipalRole callerRole,
        GatePolicyEvaluator? policyEvaluator,
        Func<LocalGateRequest, CancellationToken, Task<bool>>? onGateRequired,
        Func<string, ValueTask> onDelta,
        CancellationToken ct)
    {
        var output = new StringBuilder();
        var maxTurns = Math.Clamp(_options.MaxToolTurns, 1, 20);
        var url = config.BaseUrl.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)
            ? config.BaseUrl
            : config.BaseUrl + "/messages";

        var messages = new List<AnthropicMessageDto>
        {
            new()
            {
                Role = "user",
                Content = [new AnthropicContentBlockDto { Type = "text", Text = prompt }],
            },
        };
        var tools = BuildAnthropicToolDefinitions(mode);
        var systemPrompt = BuildSystemPrompt(mode, workspaceRoot);

        for (var turn = 1; turn <= maxTurns; turn++)
        {
            ct.ThrowIfCancellationRequested();

            var reqDto = new AnthropicMessagesRequestDto
            {
                Model = config.Model,
                MaxTokens = 2048,
                System = systemPrompt,
                Messages = messages,
                Tools = tools,
            };

            using var httpReq = new HttpRequestMessage(HttpMethod.Post, url);
            httpReq.Headers.TryAddWithoutValidation("x-api-key", config.ApiKey);
            httpReq.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            httpReq.Content = new StringContent(
                JsonSerializer.Serialize(reqDto, FullJsonContext.Default.AnthropicMessagesRequestDto),
                Encoding.UTF8,
                "application/json");

            using var resp = await _httpClient.SendAsync(httpReq, ct).ConfigureAwait(false);
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new LocalModeExecutionResult(
                    false,
                    output.ToString(),
                    sessionId,
                    "model_http_error",
                    $"Anthropic endpoint returned {(int)resp.StatusCode}: {body}");
            }

            AnthropicMessagesResponseDto? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize(body, FullJsonContext.Default.AnthropicMessagesResponseDto);
            }
            catch (JsonException ex)
            {
                return new LocalModeExecutionResult(false, output.ToString(), sessionId, "model_invalid_json", ex.Message);
            }

            if (parsed?.Error is { Message: not null } apiErr)
                return new LocalModeExecutionResult(false, output.ToString(), sessionId, "model_api_error", apiErr.Message);

            var blocks = parsed?.Content ?? [];
            messages.Add(new AnthropicMessageDto { Role = "assistant", Content = blocks });

            var toolUses = new List<AnthropicContentBlockDto>();
            foreach (var block in blocks)
            {
                if (block.Type == "text" && !string.IsNullOrWhiteSpace(block.Text))
                {
                    var chunk = output.Length > 0 && !output.ToString().EndsWith('\n')
                        ? "\n" + block.Text
                        : block.Text;
                    output.Append(chunk);
                    await onDelta(chunk).ConfigureAwait(false);
                }
                else if (block.Type == "tool_use")
                {
                    toolUses.Add(block);
                }
            }

            if (toolUses.Count == 0)
            {
                return new LocalModeExecutionResult(true, output.ToString(), sessionId);
            }

            var toolResultBlocks = new List<AnthropicContentBlockDto>();
            foreach (var use in toolUses)
            {
                var useId = use.Id ?? $"tool_{turn}_{Guid.NewGuid():N}"[..16];
                var toolName = use.Name?.Trim() ?? string.Empty;
                var rawArgs = use.Input is { ValueKind: JsonValueKind.Object } el ? el.GetRawText() : "{}";

                var toolResultText = await ExecuteModelToolCallAsync(
                    turn,
                    toolName,
                    rawArgs,
                    workspaceId,
                    mode,
                    callerRole,
                    policyEvaluator,
                    onGateRequired,
                    output,
                    onDelta,
                    ct).ConfigureAwait(false);

                toolResultBlocks.Add(new AnthropicContentBlockDto
                {
                    Type = "tool_result",
                    ToolUseId = useId,
                    Content = toolResultText,
                    IsError = toolResultText.StartsWith("ERROR:", StringComparison.Ordinal),
                });
            }

            messages.Add(new AnthropicMessageDto { Role = "user", Content = toolResultBlocks });
        }

        var limitNotice = $"\n[step:limit] Reached maximum tool loop turns ({maxTurns}).";
        output.Append(limitNotice);
        await onDelta(limitNotice).ConfigureAwait(false);
        return new LocalModeExecutionResult(true, output.ToString(), sessionId);
    }

    private async Task<string> ExecuteModelToolCallAsync(
        int turn,
        string requestedToolName,
        string rawArgsJson,
        string workspaceId,
        WorkMode mode,
        PrincipalRole callerRole,
        GatePolicyEvaluator? policyEvaluator,
        Func<LocalGateRequest, CancellationToken, Task<bool>>? onGateRequired,
        StringBuilder output,
        Func<string, ValueTask> onDelta,
        CancellationToken ct)
    {
        var mappedToolId = MapToolName(requestedToolName);
        if (mappedToolId is null)
        {
            var err = $"[tool:{requestedToolName}] error (unknown_tool): Tool '{requestedToolName}' is not available.\n";
            output.Append(err);
            await onDelta(err).ConfigureAwait(false);
            return $"ERROR: unknown_tool '{requestedToolName}'.";
        }

        var briefArgs = rawArgsJson.Length > 140 ? rawArgsJson[..140] + "..." : rawArgsJson;
        var stepLine = $"[step {turn}] tool:{requestedToolName}({briefArgs})\n";
        output.Append(stepLine);
        await onDelta(stepLine).ConfigureAwait(false);

        // Enforce read-only audit invariant in Review mode
        if (mode == WorkMode.Review && mappedToolId is "file_write" or "shell_exec")
        {
            var denyLine = $"[gate:denied] {requestedToolName}: Review mode is read-only and forbids write/shell mutations.\n";
            output.Append(denyLine);
            await onDelta(denyLine).ConfigureAwait(false);
            return "ERROR: policy_denied — Review mode is read-only; mutations are forbidden.";
        }

        JsonDocument? argsDoc = null;
        try
        {
            argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(rawArgsJson) ? "{}" : rawArgsJson);
            var normalizedArgs = NormalizeToolArguments(mappedToolId, argsDoc.RootElement);

            var result = await _toolHost.InvokeAsync(
                workspaceId,
                mappedToolId,
                normalizedArgs,
                callerRole,
                policyEvaluator,
                ct).ConfigureAwait(false);

            if (!result.Ok && result.ErrorCode == "gate_required")
            {
                var gateReq = new LocalGateRequest(
                    requestedToolName,
                    mappedToolId,
                    briefArgs,
                    result.ErrorMessage ?? "Approval gate required by access preset policy.");

                var gateNotice = $"[gate:required] {requestedToolName}: {gateReq.Reason}\n";
                output.Append(gateNotice);
                await onDelta(gateNotice).ConfigureAwait(false);

                if (onGateRequired is not null && await onGateRequired(gateReq, ct).ConfigureAwait(false))
                {
                    var approvedNotice = $"[gate:approved] {requestedToolName}\n";
                    output.Append(approvedNotice);
                    await onDelta(approvedNotice).ConfigureAwait(false);

                    // Execute after explicit gate approval (still enforcing workspace boundary & guest isolation)
                    result = await _toolHost.InvokeAsync(
                        workspaceId,
                        mappedToolId,
                        normalizedArgs,
                        callerRole,
                        policyEvaluator: null,
                        ct).ConfigureAwait(false);
                }
                else
                {
                    var rejectedNotice = $"[gate:blocked] {requestedToolName} was not approved.\n";
                    output.Append(rejectedNotice);
                    await onDelta(rejectedNotice).ConfigureAwait(false);
                    return $"ERROR: gate_required — {gateReq.Reason}";
                }
            }

            if (!result.Ok)
            {
                var errLine = $"[tool:{requestedToolName}] error ({result.ErrorCode}): {result.ErrorMessage}\n";
                output.Append(errLine);
                await onDelta(errLine).ConfigureAwait(false);
                return $"ERROR: {result.ErrorCode} — {result.ErrorMessage}";
            }

            var previewSummary = FirstLineSummary(result.Preview);
            var okLine = $"[tool:{requestedToolName}] ok ({previewSummary})\n";
            output.Append(okLine);
            await onDelta(okLine).ConfigureAwait(false);
            return string.IsNullOrEmpty(result.Preview) ? "(ok, empty output)" : result.Preview;
        }
        catch (JsonException ex)
        {
            var errLine = $"[tool:{requestedToolName}] error (invalid_json): {ex.Message}\n";
            output.Append(errLine);
            await onDelta(errLine).ConfigureAwait(false);
            return $"ERROR: invalid_json — {ex.Message}";
        }
        finally
        {
            argsDoc?.Dispose();
        }
    }

    internal static string? MapToolName(string name) => name.Trim().ToLowerInvariant() switch
    {
        "read_file" or "file_read" => "file_read",
        "write_file" or "file_write" => "file_write",
        "list_directory" or "file_list" => "file_list",
        "search" or "text_search" => "text_search",
        "run_command" or "shell_exec" => "shell_exec",
        "git_status" => "git_status",
        "git_diff" => "git_diff",
        _ => null,
    };

    private static JsonElement NormalizeToolArguments(string mappedToolId, JsonElement raw)
    {
        if (mappedToolId == "shell_exec" && raw.ValueKind == JsonValueKind.Object)
        {
            // Support either {executable, arguments} or {command} convenience form
            if (!raw.TryGetProperty("executable", out _) && raw.TryGetProperty("command", out var cmdProp) && cmdProp.ValueKind == JsonValueKind.String)
            {
                var tokens = CommandTokenSplitter.Split(cmdProp.GetString() ?? string.Empty);
                if (tokens.Count > 0)
                {
                    var dto = new ShellExecArgsDto
                    {
                        Executable = tokens[0],
                        Arguments = tokens.Count > 1 ? tokens.Skip(1).ToList() : [],
                    };
                    return JsonSerializer.SerializeToElement(dto, FullJsonContext.Default.ShellExecArgsDto);
                }
            }
        }
        return raw;
    }

    private static string BuildSystemPrompt(WorkMode mode, string workspaceRoot)
    {
        var policyNote = mode switch
        {
            WorkMode.Review => "You are in Review mode (strictly read-only audit; inspect files and git diff, report concrete findings).",
            WorkMode.Plan => "You are in Plan mode (inspect the repository first and produce a concrete, file-grounded implementation plan).",
            WorkMode.Spec => "You are in Spec mode (inspect existing code and produce a crisp specification with acceptance criteria).",
            WorkMode.Team => "You are in Team mode (decompose work into parallelizable slices grounded in repository modules).",
            WorkMode.Correction => "You are in Correction mode (inspect failing code/tests, identify root cause, and verify fixes).",
            WorkMode.ArtEx => "You are in ArtEx mode (explore architectural trade-offs grounded in the actual workspace).",
            _ => "You are in Solo mode (inspect workspace files and execute changes accurately using the provided sandboxed tools).",
        };

        return $"You are TinadecTerminal LocalCore running in {mode} mode for workspace '{workspaceRoot}'. {policyNote} Always ground your answer in real tool outputs.";
    }

    private static List<OpenAiToolDefinitionDto> BuildOpenAiToolDefinitions(WorkMode mode)
    {
        var specs = BuildToolSpecs(mode);
        return specs.Select(s => new OpenAiToolDefinitionDto
        {
            Type = "function",
            Function = new OpenAiToolFunctionDefDto
            {
                Name = s.Name,
                Description = s.Description,
                Parameters = s.Schema,
            },
        }).ToList();
    }

    private static List<AnthropicToolDefinitionDto> BuildAnthropicToolDefinitions(WorkMode mode)
    {
        var specs = BuildToolSpecs(mode);
        return specs.Select(s => new AnthropicToolDefinitionDto
        {
            Name = s.Name,
            Description = s.Description,
            InputSchema = s.Schema,
        }).ToList();
    }

    private static List<(string Name, string Description, JsonSchemaObjectDto Schema)> BuildToolSpecs(WorkMode mode)
    {
        var list = new List<(string, string, JsonSchemaObjectDto)>
        {
            ("read_file", "Read text lines from a workspace file.", new JsonSchemaObjectDto
            {
                Properties = new Dictionary<string, JsonSchemaPropertyDto>
                {
                    ["path"] = new() { Type = "string", Description = "Relative path inside the workspace." },
                    ["start_line"] = new() { Type = "integer", Description = "1-based start line." },
                    ["max_lines"] = new() { Type = "integer", Description = "Maximum lines to read (1-500)." },
                },
                Required = ["path"],
            }),
            ("list_directory", "List files and subdirectories in a workspace directory.", new JsonSchemaObjectDto
            {
                Properties = new Dictionary<string, JsonSchemaPropertyDto>
                {
                    ["path"] = new() { Type = "string", Description = "Relative directory path (default '.')." },
                },
            }),
            ("search", "Search for literal text across workspace files.", new JsonSchemaObjectDto
            {
                Properties = new Dictionary<string, JsonSchemaPropertyDto>
                {
                    ["query"] = new() { Type = "string", Description = "Literal text query." },
                    ["path"] = new() { Type = "string", Description = "Optional relative subdirectory." },
                    ["max_results"] = new() { Type = "integer", Description = "Max matching lines (1-100)." },
                },
                Required = ["query"],
            }),
            ("git_status", "Inspect git working tree status in the workspace.", new JsonSchemaObjectDto
            {
                Properties = new Dictionary<string, JsonSchemaPropertyDto>
                {
                    ["working_directory"] = new() { Type = "string", Description = "Optional relative directory." },
                },
            }),
            ("git_diff", "Inspect git unified diff in the workspace.", new JsonSchemaObjectDto
            {
                Properties = new Dictionary<string, JsonSchemaPropertyDto>
                {
                    ["working_directory"] = new() { Type = "string", Description = "Optional relative directory." },
                    ["staged"] = new() { Type = "boolean", Description = "Inspect staged diff when true." },
                },
            }),
        };

        if (mode != WorkMode.Review)
        {
            list.Add(("write_file", "Write UTF-8 text content to a workspace file.", new JsonSchemaObjectDto
            {
                Properties = new Dictionary<string, JsonSchemaPropertyDto>
                {
                    ["path"] = new() { Type = "string", Description = "Relative file path." },
                    ["content"] = new() { Type = "string", Description = "Full file content." },
                },
                Required = ["path", "content"],
            }));
            list.Add(("run_command", "Execute a validated command inside the workspace.", new JsonSchemaObjectDto
            {
                Properties = new Dictionary<string, JsonSchemaPropertyDto>
                {
                    ["executable"] = new() { Type = "string", Description = "Executable name (e.g. dotnet, git)." },
                    ["arguments"] = new() { Type = "array", Description = "Command arguments.", Items = new JsonSchemaItemsDto { Type = "string" } },
                    ["working_directory"] = new() { Type = "string", Description = "Optional relative working directory." },
                    ["timeout_ms"] = new() { Type = "integer", Description = "Timeout in milliseconds." },
                },
                Required = ["executable"],
            }));
        }

        return list;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
        {
            if (!string.IsNullOrWhiteSpace(v))
                return v.Trim();
        }
        return null;
    }

    private static string FirstLineSummary(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "empty";

        var lines = text.Split('\n');
        var first = lines[0].Trim();
        if (first.Length > 72)
            first = first[..72] + "...";
        return lines.Length > 1 ? $"{lines.Length} lines; {first}" : first;
    }
}

internal static class CommandTokenSplitter
{
    public static List<string> Split(string input)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(input))
            return tokens;

        var current = new StringBuilder();
        char? quote = null;
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (quote.HasValue)
            {
                if (ch == quote.Value)
                {
                    quote = null;
                }
                else
                {
                    current.Append(ch);
                }
            }
            else if (ch is '"' or '\'')
            {
                quote = ch;
            }
            else if (char.IsWhiteSpace(ch))
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
            tokens.Add(current.ToString());

        return tokens;
    }
}
#endif
