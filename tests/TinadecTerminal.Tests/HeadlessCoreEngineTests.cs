using System.Net;
using System.Text;
using System.Text.Json;
using TinadecTerminal.Full;
using TinadecTerminal.Probe;
using TinadecTerminal.Security;
using TinadecTerminal.Tools;

namespace TinadecTerminal.Tests;

public sealed class HeadlessCoreEngineTests : IDisposable
{
    private readonly string _tempRoot;

    public HeadlessCoreEngineTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "tinadec_headless_tests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup race on Windows.
        }
    }

    private sealed class FakeCommandRunner(Func<string, IReadOnlyList<string>, string?, CommandRunResult> handler) : ICommandRunner
    {
        public List<(string Exe, IReadOnlyList<string> Args, string? Cwd)> Calls { get; } = [];

        public Task<CommandRunResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory = null,
            IReadOnlyDictionary<string, string>? environment = null,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((fileName, arguments, workingDirectory));
            return Task.FromResult(handler(fileName, arguments, workingDirectory));
        }
    }

    private sealed class MockHttpHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> handler) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? Body, string? AuthHeader, string? ApiKeyHeader)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : null;
            var auth = request.Headers.Authorization?.ToString();
            request.Headers.TryGetValues("x-api-key", out var apiKeys);
            Requests.Add((request.Method, request.RequestUri!.ToString(), body, auth, apiKeys?.FirstOrDefault()));
            return handler(request, body);
        }
    }

    [Fact]
    public async Task LocalWorkspaceWorkflow_ExecutesRealMultiStepInspectionAndModeChecklists()
    {
        Directory.CreateDirectory(Path.Combine(_tempRoot, "src"));
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "README.md"), "# SampleService\nHandles invoice reconciliation.\n");
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "SampleService.csproj"), "<Project Sdk=\"Microsoft.NET.Sdk\" />\n");
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "src", "Reconciler.cs"), "public sealed class InvoiceReconciler { public int ComputeTotal() => 42; }\n");

        var runner = new FakeCommandRunner((exe, args, _) =>
        {
            if (exe == "git" && args.Contains("status"))
                return new CommandRunResult(0, "## main\n M src/Reconciler.cs\n", string.Empty, false, false);
            if (exe == "git" && args.Contains("diff"))
                return new CommandRunResult(0, "+public int ComputeTotal() => 42;\n-public int ComputeTotal() => 0;\n", string.Empty, false, false);
            return new CommandRunResult(0, "ok", string.Empty, false, false);
        });

        var host = SandboxedToolHost.CreateDefault(runner);
        var engine = new HeadlessCoreEngine(
            host,
            options: new HeadlessCoreOptions { DisableCoreDiscovery = true },
            envReader: _ => null);

        var planDeltas = new List<string>();
        var planResult = await engine.RunAsync(
            "proj1",
            _tempRoot,
            WorkMode.Plan,
            ExecutionBackend.LocalCore,
            "Plan updates to InvoiceReconciler in src/Reconciler.cs",
            "sess-plan",
            chunk =>
            {
                planDeltas.Add(chunk);
                return ValueTask.CompletedTask;
            });

        Assert.True(planResult.Ok);
        Assert.Equal("local_workspace_workflow", engine.LastExecutionRoute);
        Assert.NotEmpty(planDeltas);
        Assert.Contains("[step 1/4]", planResult.Summary);
        Assert.Contains("[step 2/4]", planResult.Summary);
        Assert.Contains("[step 3/4]", planResult.Summary);
        Assert.Contains("[step 4/4]", planResult.Summary);
        Assert.Contains("SampleService.csproj", planResult.Summary);
        Assert.Contains("InvoiceReconciler", planResult.Summary);
        Assert.Contains("Grounded Implementation Plan", planResult.Summary);
        Assert.Contains("dotnet test", planResult.Summary);
        Assert.DoesNotContain("Ready in Plan mode", planResult.Summary);

        // Review mode grounds findings in real git status + diff
        var reviewResult = await engine.RunAsync(
            "proj1",
            _tempRoot,
            WorkMode.Review,
            ExecutionBackend.LocalCore,
            "Review InvoiceReconciler diff",
            "sess-review",
            _ => ValueTask.CompletedTask);

        Assert.True(reviewResult.Ok);
        Assert.Contains("Read-Only Audit Findings", reviewResult.Summary);
        Assert.Contains("src/Reconciler.cs", reviewResult.Summary);
        Assert.Contains("+1 / -1 lines", reviewResult.Summary);
    }

    [Fact]
    public async Task LocalWorkspaceWorkflow_ExecutesExplicitToolsAndEnforcesBoundariesAndGatePolicies()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "notes.txt"), "line1\nsecret_marker_99\nline3\n");

        var runner = new FakeCommandRunner((exe, args, _) =>
            new CommandRunResult(0, $"ran {exe} {string.Join(' ', args)}", string.Empty, false, false));

        var host = SandboxedToolHost.CreateDefault(runner);
        var strictEvaluator = new GatePolicyEvaluator(AccessPresetPolicy.FromKind(AccessPresetKind.SelfHand, strictOptIn: true));

        var engineBlocked = new HeadlessCoreEngine(
            host,
            policyEvaluator: strictEvaluator,
            options: new HeadlessCoreOptions { DisableCoreDiscovery = true },
            envReader: _ => null);

        // 1. Real /read succeeds
        var readRes = await engineBlocked.RunAsync("w1", _tempRoot, WorkMode.Solo, ExecutionBackend.LocalCore, "/read notes.txt", "s1", _ => ValueTask.CompletedTask);
        Assert.True(readRes.Ok);
        Assert.Contains("secret_marker_99", readRes.Summary);

        // 2. Real /search finds marker
        var searchRes = await engineBlocked.RunAsync("w1", _tempRoot, WorkMode.Solo, ExecutionBackend.LocalCore, "/search secret_marker_99", "s1", _ => ValueTask.CompletedTask);
        Assert.True(searchRes.Ok);
        Assert.Contains("notes.txt:2: secret_marker_99", searchRes.Summary);

        // 3. Workspace boundary escape rejected
        var escapeRes = await engineBlocked.RunAsync("w1", _tempRoot, WorkMode.Solo, ExecutionBackend.LocalCore, "/read ../outside.txt", "s1", _ => ValueTask.CompletedTask);
        Assert.False(escapeRes.Ok);
        Assert.Equal("workspace_boundary_violation", escapeRes.ErrorCode);

        // 4. Protected .git metadata write rejected
        var gitWriteRes = await engineBlocked.RunAsync("w1", _tempRoot, WorkMode.Solo, ExecutionBackend.LocalCore, "/write .git/hooks/pre-commit echo pwned", "s1", _ => ValueTask.CompletedTask);
        Assert.False(gitWriteRes.Ok);
        Assert.Equal("workspace_boundary_violation", gitWriteRes.ErrorCode);

        // 5. StrictOptIn gates /run when no approval callback is attached
        var gatedRun = await engineBlocked.RunAsync("w1", _tempRoot, WorkMode.Solo, ExecutionBackend.LocalCore, "/run dotnet --version", "s1", _ => ValueTask.CompletedTask);
        Assert.False(gatedRun.Ok);
        Assert.Equal("gate_required", gatedRun.ErrorCode);
        Assert.Contains("[gate:required]", gatedRun.Summary);
        Assert.Empty(runner.Calls);

        // 6. Approving the gate allows /run to execute through SandboxedToolHost
        LocalGateRequest? capturedGate = null;
        var engineApproved = new HeadlessCoreEngine(
            host,
            policyEvaluator: strictEvaluator,
            options: new HeadlessCoreOptions { DisableCoreDiscovery = true },
            envReader: _ => null,
            onGateRequired: (req, _) =>
            {
                capturedGate = req;
                return Task.FromResult(true);
            });

        var approvedRun = await engineApproved.RunAsync("w1", _tempRoot, WorkMode.Solo, ExecutionBackend.LocalCore, "/run dotnet --version", "s1", _ => ValueTask.CompletedTask);
        Assert.True(approvedRun.Ok);
        Assert.NotNull(capturedGate);
        Assert.Equal("shell_exec", capturedGate!.MappedToolId);
        Assert.Contains("[gate:approved]", approvedRun.Summary);
        Assert.Contains("ran dotnet --version", approvedRun.Summary);
        Assert.Single(runner.Calls);

        // 7. Review mode hard-denies /write and /run
        var reviewWrite = await engineApproved.RunAsync("w1", _tempRoot, WorkMode.Review, ExecutionBackend.LocalCore, "/write output.txt hello", "s1", _ => ValueTask.CompletedTask);
        Assert.False(reviewWrite.Ok);
        Assert.Equal("policy_denied", reviewWrite.ErrorCode);
        Assert.False(File.Exists(Path.Combine(_tempRoot, "output.txt")));
    }

    [Fact]
    public async Task LocalCoreBridge_DiscoversOfficeJsonCreatesSessionAndStreamsSseRunDeltas()
    {
        var discoveryPath = Path.Combine(_tempRoot, "office.json");
        await File.WriteAllTextAsync(discoveryPath, """
        {
          "schema": "tinadec.discovery/v1",
          "product": "TinadecOffice",
          "version": "0.1.0",
          "core_default_url": "http://127.0.0.1:49123"
        }
        """);

        var projectId = Guid.NewGuid().ToString();
        var reviewModeVersionId = Guid.NewGuid().ToString();
        var sessionId = Guid.NewGuid().ToString();
        var runId = Guid.NewGuid().ToString();
        var turnId = Guid.NewGuid().ToString();

        var sessionCreateCount = 0;
        var mockHttp = new MockHttpHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path == "/api/v1/health")
            {
                return JsonResponse("""{"name":"tinadec-core","status":"ok","version":"0.1.0"}""");
            }
            if (req.Method == HttpMethod.Post && path == "/api/v1/projects")
            {
                return JsonResponse($"{{\"id\":\"{projectId}\",\"name\":\"repo\",\"path\":\"/tmp/repo\"}}", HttpStatusCode.Created);
            }
            if (req.Method == HttpMethod.Get && path == "/api/v1/agent-modes")
            {
                return JsonResponse($"[{{\"id\":\"{Guid.NewGuid()}\",\"slug\":\"review\",\"display_name\":\"Review\",\"status\":\"published\",\"latest_published_mode_version_id\":\"{reviewModeVersionId}\"}}]");
            }
            if (req.Method == HttpMethod.Post && path == "/api/v1/sessions")
            {
                sessionCreateCount++;
                Assert.Contains(reviewModeVersionId, body);
                return JsonResponse($"{{\"id\":\"{sessionId}\",\"project_id\":\"{projectId}\",\"title\":\"Terminal\"}}", HttpStatusCode.Created);
            }
            if (req.Method == HttpMethod.Post && path == $"/api/v1/sessions/{sessionId}/interactions")
            {
                return JsonResponse($"{{\"interaction_id\":\"{Guid.NewGuid()}\",\"session_id\":\"{sessionId}\",\"run_id\":\"{runId}\",\"turn_id\":\"{turnId}\",\"status\":\"admitted\"}}", HttpStatusCode.Created);
            }
            if (req.Method == HttpMethod.Get && path == $"/api/v1/runs/{runId}/stream")
            {
                var sse = string.Join('\n',
                    ": heartbeat",
                    "",
                    "event: text_delta",
                    "data: {\"seq\":1,\"kind\":\"text_delta\",\"delta\":\"Audit finding: \"}",
                    "",
                    "event: text_delta",
                    "data: {\"seq\":2,\"kind\":\"text_delta\",\"delta\":\"zero warnings detected.\"}",
                    "",
                    "event: run.completed",
                    "data: {\"seq\":3,\"kind\":\"run.completed\",\"finish_reason\":\"stop\"}",
                    "");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var engine = new HeadlessCoreEngine(
            SandboxedToolHost.CreateDefault(),
            options: new HeadlessCoreOptions { DiscoveryManifestPath = discoveryPath },
            httpClient: new HttpClient(mockHttp),
            envReader: _ => null);

        var deltas = new List<string>();
        var res1 = await engine.RunAsync(
            "p1",
            _tempRoot,
            WorkMode.Review,
            ExecutionBackend.LocalCore,
            "Audit latest diff",
            "tui-sess-1",
            chunk =>
            {
                deltas.Add(chunk);
                return ValueTask.CompletedTask;
            });

        Assert.True(res1.Ok);
        Assert.Equal("local_core_api", engine.LastExecutionRoute);
        Assert.Equal(sessionId, res1.SessionRef);
        Assert.Equal("Audit finding: zero warnings detected.", res1.Summary);
        Assert.Equal(2, deltas.Count);
        Assert.Equal(1, sessionCreateCount);

        // Second call with same local session key reuses the remote DmaEA session
        var res2 = await engine.RunAsync(
            "p1",
            _tempRoot,
            WorkMode.Review,
            ExecutionBackend.LocalCore,
            "Follow-up audit",
            "tui-sess-1",
            _ => ValueTask.CompletedTask);

        Assert.True(res2.Ok);
        Assert.Equal(1, sessionCreateCount);
    }

    [Fact]
    public async Task ModelToolLoop_ExecutesMultiTurnOpenAiFunctionCallingWithSandboxedToolsAndGatePolicy()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "version.txt"), "release-2026.12");

        var runner = new FakeCommandRunner((exe, args, _) =>
            new CommandRunResult(0, $"executed:{exe}:{string.Join(',', args)}", string.Empty, false, false));
        var host = SandboxedToolHost.CreateDefault(runner);

        var turn = 0;
        var mockHttp = new MockHttpHandler((req, body) =>
        {
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.EndsWith("/chat/completions", req.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer sk-test-openai-key", req.Headers.Authorization!.ToString());

            turn++;
            if (turn == 1)
            {
                // Turn 1: ask to read_file and run_command (run_command will be gated under StrictOptIn!)
                return JsonResponse("""
                {
                  "id": "chatcmpl-1",
                  "choices": [
                    {
                      "index": 0,
                      "finish_reason": "tool_calls",
                      "message": {
                        "role": "assistant",
                        "content": "Inspecting workspace file and checking runtime...",
                        "tool_calls": [
                          {
                            "id": "call_read_1",
                            "type": "function",
                            "function": {
                              "name": "read_file",
                              "arguments": "{\"path\":\"version.txt\"}"
                            }
                          },
                          {
                            "id": "call_run_1",
                            "type": "function",
                            "function": {
                              "name": "run_command",
                              "arguments": "{\"executable\":\"dotnet\",\"arguments\":[\"--info\"]}"
                            }
                          }
                        ]
                      }
                    }
                  ]
                }
                """);
            }

            // Turn 2: verify real tool results were returned to the model!
            Assert.NotNull(body);
            Assert.Contains("release-2026.12", body);
            Assert.Contains("gate_required", body);

            return JsonResponse("""
            {
              "id": "chatcmpl-2",
              "choices": [
                {
                  "index": 0,
                  "finish_reason": "stop",
                  "message": {
                    "role": "assistant",
                    "content": "Verified version.txt contains release-2026.12; shell command was safely gated."
                  }
                }
              ]
            }
            """);
        });

        var strictEvaluator = new GatePolicyEvaluator(AccessPresetPolicy.FromKind(AccessPresetKind.SelfHand, strictOptIn: true));
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["TINADEC_API_KEY"] = "sk-test-openai-key",
            ["TINADEC_API_BASE"] = "https://mock-llm.local/v1",
            ["TINADEC_MODEL"] = "gpt-4o-mini",
        };

        var engine = new HeadlessCoreEngine(
            host,
            policyEvaluator: strictEvaluator,
            options: new HeadlessCoreOptions { DisableCoreDiscovery = true },
            httpClient: new HttpClient(mockHttp),
            envReader: key => env.TryGetValue(key, out var val) ? val : null);

        var deltas = new List<string>();
        var result = await engine.RunAsync(
            "proj-llm",
            _tempRoot,
            WorkMode.Solo,
            ExecutionBackend.LocalCore,
            "Read version.txt and check dotnet info",
            "sess-llm-1",
            chunk =>
            {
                deltas.Add(chunk);
                return ValueTask.CompletedTask;
            });

        Assert.True(result.Ok);
        Assert.Equal("model_tool_loop", engine.LastExecutionRoute);
        Assert.Equal(2, turn);
        Assert.Contains("[step 1] tool:read_file", result.Summary);
        Assert.Contains("[tool:read_file] ok", result.Summary);
        Assert.Contains("[gate:required] run_command", result.Summary);
        Assert.Contains("Verified version.txt contains release-2026.12", result.Summary);
        Assert.Empty(runner.Calls); // High-risk shell was blocked by strict gate!
        Assert.True(deltas.Count >= 4);
    }

    [Fact]
    public async Task ModelToolLoop_SupportsAnthropicMessagesToolUseLoop()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "app.cs"), "// marker_anthropic_ok\n");
        var host = SandboxedToolHost.CreateDefault();

        var turn = 0;
        var mockHttp = new MockHttpHandler((req, body) =>
        {
            Assert.EndsWith("/messages", req.RequestUri!.AbsolutePath);
            Assert.True(req.Headers.TryGetValues("x-api-key", out var keys) && keys.First() == "sk-ant-test-key");

            turn++;
            if (turn == 1)
            {
                return JsonResponse("""
                {
                  "id": "msg_1",
                  "stop_reason": "tool_use",
                  "content": [
                    { "type": "text", "text": "Searching workspace..." },
                    { "type": "tool_use", "id": "toolu_1", "name": "search", "input": { "query": "marker_anthropic_ok" } }
                  ]
                }
                """);
            }

            Assert.Contains("app.cs:1: // marker_anthropic_ok", body);
            return JsonResponse("""
            {
              "id": "msg_2",
              "stop_reason": "end_turn",
              "content": [
                { "type": "text", "text": "Found marker_anthropic_ok in app.cs line 1." }
              ]
            }
            """);
        });

        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["ANTHROPIC_API_KEY"] = "sk-ant-test-key",
            ["ANTHROPIC_BASE_URL"] = "https://mock-anthropic.local/v1",
        };

        var engine = new HeadlessCoreEngine(
            host,
            options: new HeadlessCoreOptions { DisableCoreDiscovery = true },
            httpClient: new HttpClient(mockHttp),
            envReader: key => env.TryGetValue(key, out var val) ? val : null);

        var result = await engine.RunAsync(
            "proj-ant",
            _tempRoot,
            WorkMode.Solo,
            ExecutionBackend.LocalCore,
            "Find marker_anthropic_ok",
            "sess-ant-1",
            _ => ValueTask.CompletedTask);

        Assert.True(result.Ok);
        Assert.Equal("model_tool_loop", engine.LastExecutionRoute);
        Assert.Equal(2, turn);
        Assert.Contains("Found marker_anthropic_ok in app.cs line 1.", result.Summary);
    }

    [Fact]
    public async Task LocalCore_FallsBackToWorkspaceWorkflowWhenDiscoveredCoreIsUnhealthy()
    {
        var discoveryPath = Path.Combine(_tempRoot, "office.json");
        await File.WriteAllTextAsync(discoveryPath, """
        {
          "schema": "tinadec.discovery/v1",
          "product": "TinadecOffice",
          "core_default_url": "http://127.0.0.1:49999"
        }
        """);
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "README.md"), "# FallbackRepo\n");

        var mockHttp = new MockHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var engine = new HeadlessCoreEngine(
            SandboxedToolHost.CreateDefault(),
            options: new HeadlessCoreOptions { DiscoveryManifestPath = discoveryPath },
            httpClient: new HttpClient(mockHttp),
            envReader: _ => null);

        var res = await engine.RunAsync("p1", _tempRoot, WorkMode.Spec, ExecutionBackend.LocalCore, "Draft spec for FallbackRepo", "s-fb", _ => ValueTask.CompletedTask);
        Assert.True(res.Ok);
        Assert.Equal("local_workspace_workflow", engine.LastExecutionRoute);
        Assert.Contains("Specification & Acceptance Checklist", res.Summary);
        Assert.Contains("README.md", res.Summary);
    }

    [Fact]
    public async Task LocalCore_EnforcesGuestZeroVisibilityBoundary()
    {
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "secret.txt"), "top-secret");

        var engine = new HeadlessCoreEngine(
            SandboxedToolHost.CreateDefault(),
            policyEvaluator: new GatePolicyEvaluator(AccessPresetPolicy.FromKind(AccessPresetKind.TeamShared)),
            options: new HeadlessCoreOptions { DisableCoreDiscovery = true, DefaultCallerRole = PrincipalRole.Guest },
            envReader: _ => null);

        var res = await engine.RunAsync("p1", _tempRoot, WorkMode.Solo, ExecutionBackend.LocalCore, "/read secret.txt", "s-guest", _ => ValueTask.CompletedTask);
        Assert.False(res.Ok);
        Assert.Equal("guest_forbidden", res.ErrorCode);
        Assert.DoesNotContain("top-secret", res.Summary);
    }

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode statusCode = HttpStatusCode.OK) =>
        new(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
}
