#if TINADEC_FULL_PROFILE
using System.Text;
using System.Text.Json;
using TinadecTerminal.Bus;
using TinadecTerminal.Security;
using TinadecTerminal.Tools;

namespace TinadecTerminal.Full;

/// <summary>
/// Path C: Deterministic Local Workspace Workflow Engine (Offline Zero-Key Fallback).
/// Executes genuine multi-step workspace inspection, search, file reads, git status/diff,
/// and gated command/write operations strictly through SandboxedToolHost + GatePolicyEvaluator.
/// Produces mode-specific structured output grounded in real workspace files and command outputs.
/// </summary>
public sealed class LocalWorkspaceWorkflowEngine
{
    private static readonly HashSet<string> StopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "with", "that", "this", "from", "into", "about", "what", "how",
        "check", "inspect", "review", "plan", "spec", "team", "solo", "fix", "correction",
        "artex", "code", "file", "files", "repo", "repository", "workspace", "project",
        "please", "show", "list", "find", "make", "create", "update", "analyze", "summary",
        "summarize", "architecture", "status", "changes", "current", "all", "are", "can", "you",
    };

    private readonly SandboxedToolHost _toolHost;

    public LocalWorkspaceWorkflowEngine(SandboxedToolHost toolHost)
    {
        _toolHost = toolHost ?? throw new ArgumentNullException(nameof(toolHost));
    }

    public static bool IsExplicitToolCommand(string prompt)
    {
        var trimmed = prompt.Trim();
        if (!trimmed.StartsWith('/'))
            return false;

        var space = trimmed.IndexOf(' ');
        var cmd = (space > 0 ? trimmed[..space] : trimmed).ToLowerInvariant();
        return cmd is "/read" or "/ls" or "/list" or "/search" or "/git" or "/run" or "/write";
    }

    public async Task<LocalModeExecutionResult> RunAsync(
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
        var trimmed = prompt.Trim();
        if (IsExplicitToolCommand(trimmed))
        {
            return await ExecuteExplicitToolCommandAsync(
                workspaceId,
                mode,
                trimmed,
                sessionId,
                callerRole,
                policyEvaluator,
                onGateRequired,
                onDelta,
                cancellationToken).ConfigureAwait(false);
        }

        return await ExecuteMultiStepWorkflowAsync(
            workspaceId,
            workspaceRoot,
            mode,
            trimmed,
            sessionId,
            callerRole,
            policyEvaluator,
            onDelta,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<LocalModeExecutionResult> ExecuteExplicitToolCommandAsync(
        string workspaceId,
        WorkMode mode,
        string commandLine,
        string sessionId,
        PrincipalRole callerRole,
        GatePolicyEvaluator? policyEvaluator,
        Func<LocalGateRequest, CancellationToken, Task<bool>>? onGateRequired,
        Func<string, ValueTask> onDelta,
        CancellationToken ct)
    {
        var tokens = CommandTokenSplitter.Split(commandLine);
        var cmd = tokens[0].ToLowerInvariant();
        var output = new StringBuilder();

        async ValueTask EmitAsync(string text)
        {
            output.Append(text);
            await onDelta(text).ConfigureAwait(false);
        }

        string toolId;
        JsonElement argsElement;
        string summaryLabel;

        switch (cmd)
        {
            case "/read":
            {
                if (tokens.Count < 2)
                {
                    await EmitAsync("Usage: /read <relative-path> [start_line] [max_lines]\n").ConfigureAwait(false);
                    return new LocalModeExecutionResult(false, output.ToString(), sessionId, "invalid_arguments", "Missing file path for /read.");
                }

                var startLine = tokens.Count >= 3 && int.TryParse(tokens[2], out var s) ? s : (int?)null;
                var maxLines = tokens.Count >= 4 && int.TryParse(tokens[3], out var m) ? m : (int?)null;
                toolId = "file_read";
                argsElement = JsonSerializer.SerializeToElement(
                    new FileReadArgsDto { Path = tokens[1], StartLine = startLine, MaxLines = maxLines },
                    FullJsonContext.Default.FileReadArgsDto);
                summaryLabel = $"file_read({tokens[1]})";
                break;
            }

            case "/ls":
            case "/list":
            {
                var path = tokens.Count >= 2 ? tokens[1] : ".";
                toolId = "file_list";
                argsElement = JsonSerializer.SerializeToElement(
                    new FileListArgsDto { Path = path },
                    FullJsonContext.Default.FileListArgsDto);
                summaryLabel = $"file_list({path})";
                break;
            }

            case "/search":
            {
                if (tokens.Count < 2)
                {
                    await EmitAsync("Usage: /search <query> [relative-path]\n").ConfigureAwait(false);
                    return new LocalModeExecutionResult(false, output.ToString(), sessionId, "invalid_arguments", "Missing search query for /search.");
                }

                var query = tokens[1];
                var path = tokens.Count >= 3 ? tokens[2] : ".";
                toolId = "text_search";
                argsElement = JsonSerializer.SerializeToElement(
                    new TextSearchArgsDto { Query = query, Path = path, MaxResults = 40 },
                    FullJsonContext.Default.TextSearchArgsDto);
                summaryLabel = $"text_search(\"{query}\", {path})";
                break;
            }

            case "/git":
            {
                var sub = tokens.Count >= 2 ? tokens[1].ToLowerInvariant() : "status";
                if (sub == "diff")
                {
                    var staged = tokens.Skip(2).Any(t => t is "--staged" or "--cached");
                    toolId = "git_diff";
                    argsElement = JsonSerializer.SerializeToElement(
                        new GitDiffArgsDto { WorkingDirectory = ".", Staged = staged },
                        FullJsonContext.Default.GitDiffArgsDto);
                    summaryLabel = staged ? "git_diff(--staged)" : "git_diff()";
                }
                else
                {
                    toolId = "git_status";
                    argsElement = JsonSerializer.SerializeToElement(
                        new GitStatusArgsDto { WorkingDirectory = "." },
                        FullJsonContext.Default.GitStatusArgsDto);
                    summaryLabel = "git_status()";
                }
                break;
            }

            case "/run":
            {
                if (tokens.Count < 2)
                {
                    await EmitAsync("Usage: /run <executable> [args...]\n").ConfigureAwait(false);
                    return new LocalModeExecutionResult(false, output.ToString(), sessionId, "invalid_arguments", "Missing executable for /run.");
                }

                if (mode == WorkMode.Review)
                {
                    await EmitAsync("[gate:denied] /run is forbidden in read-only Review mode.\n").ConfigureAwait(false);
                    return new LocalModeExecutionResult(false, output.ToString(), sessionId, "policy_denied", "Review mode is read-only and forbids shell execution.");
                }

                toolId = "shell_exec";
                argsElement = JsonSerializer.SerializeToElement(
                    new ShellExecArgsDto
                    {
                        Executable = tokens[1],
                        Arguments = tokens.Count > 2 ? tokens.Skip(2).ToList() : [],
                        WorkingDirectory = ".",
                    },
                    FullJsonContext.Default.ShellExecArgsDto);
                summaryLabel = $"shell_exec({string.Join(' ', tokens.Skip(1))})";
                break;
            }

            case "/write":
            {
                if (tokens.Count < 3)
                {
                    await EmitAsync("Usage: /write <relative-path> <content>\n").ConfigureAwait(false);
                    return new LocalModeExecutionResult(false, output.ToString(), sessionId, "invalid_arguments", "Usage: /write <relative-path> <content>.");
                }

                if (mode == WorkMode.Review)
                {
                    await EmitAsync("[gate:denied] /write is forbidden in read-only Review mode.\n").ConfigureAwait(false);
                    return new LocalModeExecutionResult(false, output.ToString(), sessionId, "policy_denied", "Review mode is read-only and forbids file writes.");
                }

                // Preserve everything after "/write <path> " as content
                var pathToken = tokens[1];
                var contentStart = FindContentAfterPath(commandLine, pathToken);
                var content = contentStart >= 0 ? commandLine[contentStart..] : string.Join(' ', tokens.Skip(2));

                toolId = "file_write";
                argsElement = JsonSerializer.SerializeToElement(
                    new FileWriteArgsDto { Path = pathToken, Content = content },
                    FullJsonContext.Default.FileWriteArgsDto);
                summaryLabel = $"file_write({pathToken})";
                break;
            }

            default:
                return new LocalModeExecutionResult(false, string.Empty, sessionId, "unknown_tool_command", $"Unsupported tool command '{cmd}'.");
        }

        await EmitAsync($"[{mode} | local-tool] Executing {summaryLabel}\n").ConfigureAwait(false);

        var result = await _toolHost.InvokeAsync(
            workspaceId,
            toolId,
            argsElement,
            callerRole,
            policyEvaluator,
            ct).ConfigureAwait(false);

        if (!result.Ok && result.ErrorCode == "gate_required")
        {
            var gateReq = new LocalGateRequest(cmd, toolId, summaryLabel, result.ErrorMessage ?? "Approval gate required.");
            await EmitAsync($"[gate:required] {summaryLabel}: {gateReq.Reason}\n").ConfigureAwait(false);

            if (onGateRequired is not null && await onGateRequired(gateReq, ct).ConfigureAwait(false))
            {
                await EmitAsync($"[gate:approved] {summaryLabel}\n").ConfigureAwait(false);
                result = await _toolHost.InvokeAsync(
                    workspaceId,
                    toolId,
                    argsElement,
                    callerRole,
                    policyEvaluator: null,
                    ct).ConfigureAwait(false);
            }
            else
            {
                await EmitAsync($"[gate:blocked] {summaryLabel} blocked pending approval.\n").ConfigureAwait(false);
                return new LocalModeExecutionResult(false, output.ToString(), sessionId, "gate_required", gateReq.Reason);
            }
        }

        if (!result.Ok)
        {
            await EmitAsync($"[tool:{toolId}] error ({result.ErrorCode}): {result.ErrorMessage}\n").ConfigureAwait(false);
            return new LocalModeExecutionResult(false, output.ToString(), sessionId, result.ErrorCode, result.ErrorMessage);
        }

        var bodyText = string.IsNullOrEmpty(result.Preview) ? "(empty output)" : result.Preview;
        await EmitAsync(bodyText + "\n").ConfigureAwait(false);
        return new LocalModeExecutionResult(true, output.ToString(), sessionId);
    }

    private async Task<LocalModeExecutionResult> ExecuteMultiStepWorkflowAsync(
        string workspaceId,
        string workspaceRoot,
        WorkMode mode,
        string prompt,
        string sessionId,
        PrincipalRole callerRole,
        GatePolicyEvaluator? policyEvaluator,
        Func<string, ValueTask> onDelta,
        CancellationToken ct)
    {
        var output = new StringBuilder();
        async ValueTask EmitAsync(string text)
        {
            ct.ThrowIfCancellationRequested();
            output.Append(text);
            await onDelta(text).ConfigureAwait(false);
        }

        var workspaceName = Path.GetFileName(workspaceRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(workspaceName))
            workspaceName = workspaceId;

        await EmitAsync($"[{mode} | LocalWorkspaceWorkflow] Workspace: {workspaceName} ({workspaceRoot})\n").ConfigureAwait(false);

        // Step 1: Real workspace directory listing via SandboxedToolHost
        await EmitAsync("[step 1/4] Scanning workspace layout via file_list...\n").ConfigureAwait(false);
        var listResult = await _toolHost.InvokeAsync(
            workspaceId,
            "file_list",
            JsonSerializer.SerializeToElement(new FileListArgsDto { Path = "." }, FullJsonContext.Default.FileListArgsDto),
            callerRole,
            policyEvaluator,
            ct).ConfigureAwait(false);

        if (!listResult.Ok)
        {
            await EmitAsync($"[tool:file_list] error ({listResult.ErrorCode}): {listResult.ErrorMessage}\n").ConfigureAwait(false);
            return new LocalModeExecutionResult(false, output.ToString(), sessionId, listResult.ErrorCode, listResult.ErrorMessage);
        }

        var entries = listResult.Preview
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();
        var dirs = entries.Where(e => e.EndsWith('/')).ToList();
        var topFiles = entries.Where(e => !e.EndsWith('/')).ToList();
        var detectedStacks = DetectProjectStacks(entries);

        await EmitAsync($"  Discovered {entries.Count} top-level entries ({dirs.Count} dirs, {topFiles.Count} files)" +
            (detectedStacks.Count > 0 ? $"; stack: {string.Join(", ", detectedStacks)}\n" : "\n")).ConfigureAwait(false);

        // Step 2: Real Git inspection via SandboxedToolHost
        await EmitAsync("[step 2/4] Inspecting git working tree via git_status...\n").ConfigureAwait(false);
        var gitStatusResult = await _toolHost.InvokeAsync(
            workspaceId,
            "git_status",
            JsonSerializer.SerializeToElement(new GitStatusArgsDto { WorkingDirectory = "." }, FullJsonContext.Default.GitStatusArgsDto),
            callerRole,
            policyEvaluator,
            ct).ConfigureAwait(false);

        var gitStatusLines = gitStatusResult.Ok
            ? gitStatusResult.Preview.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            : [];
        var modifiedCount = gitStatusLines.Count(l => !l.StartsWith("##", StringComparison.Ordinal));

        if (gitStatusResult.Ok)
        {
            var branchLine = gitStatusLines.FirstOrDefault(l => l.StartsWith("##", StringComparison.Ordinal)) ?? "## (detached)";
            await EmitAsync($"  Git: {branchLine} ({modifiedCount} modified/untracked entries)\n").ConfigureAwait(false);
        }
        else
        {
            await EmitAsync("  Git: not a git repository or git unavailable in this workspace.\n").ConfigureAwait(false);
        }

        ToolInvocationResult? gitDiffResult = null;
        if (gitStatusResult.Ok && (mode is WorkMode.Review or WorkMode.Correction || modifiedCount > 0))
        {
            gitDiffResult = await _toolHost.InvokeAsync(
                workspaceId,
                "git_diff",
                JsonSerializer.SerializeToElement(new GitDiffArgsDto { WorkingDirectory = ".", Staged = false }, FullJsonContext.Default.GitDiffArgsDto),
                callerRole,
                policyEvaluator,
                ct).ConfigureAwait(false);
        }

        // Step 3: Targeted file reads & keyword search grounded in prompt
        await EmitAsync("[step 3/4] Inspecting referenced files & searching workspace symbols...\n").ConfigureAwait(false);
        var referencedFiles = ExtractReferencedFiles(prompt, entries);
        var readHighlights = new List<(string Path, string Excerpt)>();
        foreach (var file in referencedFiles.Take(2))
        {
            var readRes = await _toolHost.InvokeAsync(
                workspaceId,
                "file_read",
                JsonSerializer.SerializeToElement(new FileReadArgsDto { Path = file, StartLine = 1, MaxLines = 30 }, FullJsonContext.Default.FileReadArgsDto),
                callerRole,
                policyEvaluator,
                ct).ConfigureAwait(false);

            if (readRes.Ok)
            {
                readHighlights.Add((file, readRes.Preview));
                await EmitAsync($"  Read {file} ({CountLines(readRes.Preview)} lines)\n").ConfigureAwait(false);
            }
        }

        // If prompt didn't explicitly name a file, inspect README.md if present for grounding
        if (readHighlights.Count == 0)
        {
            var readme = topFiles.FirstOrDefault(f => f.Equals("README.md", StringComparison.OrdinalIgnoreCase));
            if (readme is not null)
            {
                var readRes = await _toolHost.InvokeAsync(
                    workspaceId,
                    "file_read",
                    JsonSerializer.SerializeToElement(new FileReadArgsDto { Path = readme, StartLine = 1, MaxLines = 12 }, FullJsonContext.Default.FileReadArgsDto),
                    callerRole,
                    policyEvaluator,
                    ct).ConfigureAwait(false);

                if (readRes.Ok && !string.IsNullOrWhiteSpace(readRes.Preview))
                {
                    readHighlights.Add((readme, readRes.Preview));
                    await EmitAsync($"  Read {readme} ({CountLines(readRes.Preview)} lines)\n").ConfigureAwait(false);
                }
            }
        }

        var searchTerms = ExtractSearchTerms(prompt);
        var searchFindings = new List<(string Term, List<string> Matches)>();
        foreach (var term in searchTerms.Take(2))
        {
            var searchRes = await _toolHost.InvokeAsync(
                workspaceId,
                "text_search",
                JsonSerializer.SerializeToElement(new TextSearchArgsDto { Query = term, Path = ".", MaxResults = 10 }, FullJsonContext.Default.TextSearchArgsDto),
                callerRole,
                policyEvaluator,
                ct).ConfigureAwait(false);

            if (searchRes.Ok && !string.IsNullOrWhiteSpace(searchRes.Preview) && searchRes.Preview != "(no matches)")
            {
                var lines = searchRes.Preview.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
                searchFindings.Add((term, lines));
                await EmitAsync($"  Search '{term}': {lines.Count} match(es)\n").ConfigureAwait(false);
            }
        }

        // Step 4: Mode-specific grounded synthesis
        await EmitAsync($"[step 4/4] Synthesizing {mode} output grounded in workspace evidence...\n").ConfigureAwait(false);
        var synthesis = BuildModeSynthesis(
            mode,
            prompt,
            entries,
            dirs,
            topFiles,
            detectedStacks,
            gitStatusLines,
            gitDiffResult,
            readHighlights,
            searchFindings);

        await EmitAsync(synthesis).ConfigureAwait(false);
        return new LocalModeExecutionResult(true, output.ToString(), sessionId);
    }

    private static string BuildModeSynthesis(
        WorkMode mode,
        string prompt,
        List<string> entries,
        List<string> dirs,
        List<string> topFiles,
        List<string> stacks,
        List<string> gitStatusLines,
        ToolInvocationResult? gitDiff,
        List<(string Path, string Excerpt)> readHighlights,
        List<(string Term, List<string> Matches)> searchFindings)
    {
        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine($"### {mode} Execution Report");
        sb.AppendLine($"- Objective: {prompt}");

        if (entries.Count > 0)
            sb.AppendLine($"- Top-level entries: {string.Join(", ", entries.Take(12))}{(entries.Count > 12 ? $" (+{entries.Count - 12} more)" : string.Empty)}");
        else
            sb.AppendLine("- Top-level entries: (empty directory)");

        if (searchFindings.Count > 0)
        {
            sb.AppendLine("- Matched code references:");
            foreach (var (term, matches) in searchFindings)
            {
                foreach (var match in matches.Take(5))
                    sb.AppendLine($"  - [{term}] {match}");
            }
        }

        if (readHighlights.Count > 0)
        {
            sb.AppendLine("- Inspected file excerpts:");
            foreach (var (path, excerpt) in readHighlights)
            {
                var firstLine = excerpt.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "(empty)";
                if (firstLine.Length > 100) firstLine = firstLine[..100] + "...";
                sb.AppendLine($"  - {path}: {firstLine}");
            }
        }

        switch (mode)
        {
            case WorkMode.Plan:
                sb.AppendLine();
                sb.AppendLine("#### Grounded Implementation Plan");
                sb.AppendLine($"1. [ ] Inspect primary targets: {(searchFindings.Count > 0 ? string.Join(", ", searchFindings.SelectMany(f => f.Matches.Take(2)).Select(ExtractPathFromMatch).Distinct()) : string.Join(", ", entries.Take(4)))}.");
                sb.AppendLine($"2. [ ] Implement changes scoped to {(dirs.Count > 0 ? string.Join(", ", dirs.Take(4)) : "workspace root")}.");
                sb.AppendLine($"3. [ ] Verify with stack checks: {SuggestVerificationCommand(stacks, topFiles)}.");
                sb.AppendLine("4. [ ] Audit diff via `/git diff` and review edge cases before committing.");
                break;

            case WorkMode.Review:
                sb.AppendLine();
                sb.AppendLine("#### Read-Only Audit Findings");
                var changed = gitStatusLines.Where(l => !l.StartsWith("##", StringComparison.Ordinal)).ToList();
                if (changed.Count > 0)
                {
                    sb.AppendLine($"- Working tree modifications ({changed.Count}):");
                    foreach (var line in changed.Take(10))
                        sb.AppendLine($"  - {line}");
                }
                else
                {
                    sb.AppendLine("- Working tree is clean (no uncommitted diffs detected).");
                }

                if (gitDiff is { Ok: true } && !string.IsNullOrWhiteSpace(gitDiff.Preview))
                {
                    var diffLines = gitDiff.Preview.Split('\n');
                    var added = diffLines.Count(l => l.StartsWith('+') && !l.StartsWith("+++", StringComparison.Ordinal));
                    var removed = diffLines.Count(l => l.StartsWith('-') && !l.StartsWith("---", StringComparison.Ordinal));
                    sb.AppendLine($"- Diff summary: +{added} / -{removed} lines.");
                }
                sb.AppendLine("- Posture: read-only enforced (`/write` and `/run` blocked in Review mode).");
                break;

            case WorkMode.Spec:
                sb.AppendLine();
                sb.AppendLine("#### Specification & Acceptance Checklist");
                sb.AppendLine($"- Scope root artifacts: {(topFiles.Count > 0 ? string.Join(", ", topFiles.Take(6)) : "(none)")}.");
                sb.AppendLine($"- Acceptance 1: All changes remain contained in authorized workspace modules ({(dirs.Count > 0 ? string.Join(", ", dirs.Take(4)) : ".")}).");
                sb.AppendLine($"- Acceptance 2: Verification command passes cleanly (`{SuggestVerificationCommand(stacks, topFiles)}`).");
                sb.AppendLine("- Acceptance 3: No unintended changes reported by `/git status`.");
                break;

            case WorkMode.Team:
                sb.AppendLine();
                sb.AppendLine("#### Parallel Worker Slice Plan");
                if (dirs.Count > 0)
                {
                    var idx = 1;
                    foreach (var dir in dirs.Take(4))
                        sb.AppendLine($"- Slice {idx++}: Owner for `{dir}` — inspect & update files scoped to `{dir}`.");
                }
                else
                {
                    sb.AppendLine("- Slice 1: Workspace root implementation and verification.");
                }
                sb.AppendLine($"- Integration verifier: run `{SuggestVerificationCommand(stacks, topFiles)}` after slices converge.");
                break;

            case WorkMode.Correction:
                sb.AppendLine();
                sb.AppendLine("#### Iterative Correction Checklist");
                sb.AppendLine($"1. Reproduce issue via `/run {SuggestVerificationCommand(stacks, topFiles)}`.");
                sb.AppendLine($"2. Inspect failing location with `/search <symbol>` and `/read <file>`.");
                sb.AppendLine("3. Apply minimal patch and confirm clean diff via `/git diff`.");
                break;

            case WorkMode.ArtEx:
                sb.AppendLine();
                sb.AppendLine("#### Architectural Exploration Notes");
                sb.AppendLine($"- Detected stack: {(stacks.Count > 0 ? string.Join(", ", stacks) : "general workspace")}.");
                sb.AppendLine($"- Module boundaries: {(dirs.Count > 0 ? string.Join(", ", dirs.Take(6)) : "flat layout")}.");
                sb.AppendLine("- Next exploration probes: use `/read <file>` or `/search <term>` to trace component contracts.");
                break;

            default:
                sb.AppendLine();
                sb.AppendLine("#### Interactive Tool Actions");
                sb.AppendLine("- Direct tools available: `/ls [path]`, `/read <path>`, `/search <query>`, `/git [status|diff]`, `/run <cmd> [args...]`, `/write <path> <content>`.");
                break;
        }

        return sb.ToString();
    }

    private static List<string> DetectProjectStacks(List<string> entries)
    {
        var stacks = new List<string>();
        if (entries.Any(e => e.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
            || e.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase)
            || e.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
            || e.Equals("global.json", StringComparison.OrdinalIgnoreCase)))
        {
            stacks.Add(".NET");
        }
        if (entries.Any(e => e.Equals("package.json", StringComparison.OrdinalIgnoreCase)))
            stacks.Add("Node.js");
        if (entries.Any(e => e.Equals("go.mod", StringComparison.OrdinalIgnoreCase)))
            stacks.Add("Go");
        if (entries.Any(e => e.Equals("Cargo.toml", StringComparison.OrdinalIgnoreCase)))
            stacks.Add("Rust");
        if (entries.Any(e => e.Equals("pyproject.toml", StringComparison.OrdinalIgnoreCase) || e.Equals("requirements.txt", StringComparison.OrdinalIgnoreCase)))
            stacks.Add("Python");
        return stacks;
    }

    private static string SuggestVerificationCommand(List<string> stacks, List<string> topFiles)
    {
        if (stacks.Contains(".NET"))
        {
            var sln = topFiles.FirstOrDefault(f => f.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) || f.EndsWith(".sln", StringComparison.OrdinalIgnoreCase));
            return sln is not null ? $"dotnet test {sln}" : "dotnet test";
        }
        if (stacks.Contains("Go")) return "go test ./...";
        if (stacks.Contains("Rust")) return "cargo test";
        if (stacks.Contains("Node.js")) return "npm test";
        if (stacks.Contains("Python")) return "pytest";
        return "git status";
    }

    private static List<string> ExtractReferencedFiles(string prompt, List<string> topEntries)
    {
        var results = new List<string>();
        var rawTokens = prompt.Split([' ', '\t', '\r', '\n', ',', ';', '(', ')', '[', ']', '`', '"', '\''], StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in rawTokens)
        {
            var cleaned = token.TrimEnd('.', ':', '?');
            if (string.IsNullOrWhiteSpace(cleaned))
                continue;

            if (cleaned.Contains('/') || cleaned.Contains('\\') || cleaned.Contains('.'))
            {
                if (cleaned.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                    || cleaned.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    continue;

                if (topEntries.Any(e => e.Equals(cleaned, StringComparison.OrdinalIgnoreCase))
                    || HasKnownFileExtension(cleaned))
                {
                    if (!results.Any(r => r.Equals(cleaned, StringComparison.OrdinalIgnoreCase)))
                        results.Add(cleaned);
                }
            }
        }
        return results;
    }

    private static List<string> ExtractSearchTerms(string prompt)
    {
        var results = new List<string>();
        var rawTokens = prompt.Split([' ', '\t', '\r', '\n', ',', ';', ':', '(', ')', '[', ']', '`', '"', '\'', '?', '!'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in rawTokens)
        {
            var cleaned = token.Trim('.');
            if (cleaned.Length < 3 || cleaned.Length > 48)
                continue;
            if (cleaned.Contains('/') || cleaned.Contains('\\'))
                continue;
            if (StopWords.Contains(cleaned))
                continue;
            if (!results.Any(r => r.Equals(cleaned, StringComparison.OrdinalIgnoreCase)))
                results.Add(cleaned);
        }
        return results;
    }

    private static bool HasKnownFileExtension(string token)
    {
        var ext = Path.GetExtension(token);
        return ext.ToLowerInvariant() is ".cs" or ".csproj" or ".slnx" or ".sln" or ".md" or ".json"
            or ".toml" or ".yml" or ".yaml" or ".ts" or ".tsx" or ".js" or ".go" or ".rs" or ".py" or ".txt" or ".ps1" or ".sh";
    }

    private static string ExtractPathFromMatch(string matchLine)
    {
        var idx = matchLine.IndexOf(':');
        return idx > 0 ? matchLine[..idx] : matchLine;
    }

    private static int CountLines(string text) =>
        string.IsNullOrEmpty(text) ? 0 : text.Split('\n').Length;

    private static int FindContentAfterPath(string commandLine, string pathToken)
    {
        var idx = commandLine.IndexOf(pathToken, StringComparison.Ordinal);
        if (idx < 0) return -1;
        var after = idx + pathToken.Length;
        while (after < commandLine.Length && (commandLine[after] == '"' || commandLine[after] == '\'' || char.IsWhiteSpace(commandLine[after])))
            after++;
        return after < commandLine.Length ? after : -1;
    }
}
#endif
