using System.Net;
using System.Text;
using System.Text.Json;
using TinadecTerminal.Bus;
using TinadecTerminal.Cli;
using TinadecTerminal.ExternalAgents;
using TinadecTerminal.Full;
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
        }
    }

    private sealed class MockHttpHandler(Func<HttpRequestMessage, string?, HttpResponseMessage> handler) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : null;
            Requests.Add((request.Method, request.RequestUri!.ToString(), body));
            return handler(request, body);
        }
    }

    [Fact]
    public async Task LocalCoreBridge_DiscoversDaemonManifest_StreamsSse_RoutesApprovals_AndListsSessions()
    {
        var daemonDir = Path.Combine(_tempRoot, "daemon");
        var daemonMgr = new DaemonManager(daemonDir);
        daemonMgr.WriteManifest(new DaemonDiscoveryManifest
        {
            Pid = Environment.ProcessId,
            Profile = "full",
            Ring = "brain",
            CoreUrl = "http://127.0.0.1:49123",
            StartedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        });

        var approvalDecided = false;
        var handler = new MockHttpHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (req.Method == HttpMethod.Get && path == "/api/v1/health")
                return JsonResp("""{"name":"TinadecCore","status":"ok"}""");
            if (req.Method == HttpMethod.Get && path == "/api/v1/agent-modes")
                return JsonResp("""[{"id":"m1","slug":"plan","display_name":"Plan","latest_published_mode_version_id":"mv_plan_1"}]""");
            if (req.Method == HttpMethod.Post && path == "/api/v1/projects")
                return JsonResp("""{"id":"11111111-1111-1111-1111-111111111111","name":"ws","path":"C:/ws"}""");
            if (req.Method == HttpMethod.Post && path == "/api/v1/sessions")
                return JsonResp("""{"id":"22222222-2222-2222-2222-222222222222","title":"Terminal [Plan]"}""");
            if (req.Method == HttpMethod.Get && path == "/api/v1/sessions")
                return JsonResp("""[{"id":"22222222-2222-2222-2222-222222222222","title":"Terminal [Plan]","lifecycle_status":"active"}]""");
            if (req.Method == HttpMethod.Get && path.EndsWith("/messages", StringComparison.Ordinal))
                return JsonResp("""[{"id":"msg1","role":"user","content":"Plan refactor"},{"id":"msg2","role":"assistant","content":"Done"}]""");
            if (req.Method == HttpMethod.Post && path.EndsWith("/interactions", StringComparison.Ordinal))
                return JsonResp("""{"interaction_id":"int_1","turn_id":"turn_1","run_id":"run_99","status":"queued"}""");
            if (req.Method == HttpMethod.Post && path == "/api/v1/approvals/appr_7/decision")
            {
                approvalDecided = body?.Contains("approved", StringComparison.Ordinal) == true;
                return JsonResp("""{"ok":true}""");
            }
            if (req.Method == HttpMethod.Get && path == "/api/v1/runs/run_99/stream")
            {
                var sse = string.Join('\n',
                    "event: approval.requested",
                    "data: {\"kind\":\"approval.requested\",\"approval_id\":\"appr_7\",\"title\":\"Edit file\",\"summary\":\"Patch App.cs\"}",
                    "",
                    "event: answer.delta",
                    "data: {\"kind\":\"answer.delta\",\"delta\":\"Plan approved and ready.\"}",
                    "",
                    "event: run.completed",
                    "data: {\"kind\":\"run.completed\",\"finish_reason\":\"stop\"}",
                    "");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var host = SandboxedToolHost.CreateDefault();
        var promptedApproval = false;
        var engine = new HeadlessCoreEngine(
            host,
            options: new HeadlessCoreOptions { DaemonManifestPath = daemonMgr.ManifestPath },
            httpClient: http,
            envReader: _ => null,
            onApprovalRequired: (prompt, _) =>
            {
                promptedApproval = prompt.ApprovalId == "appr_7";
                return Task.FromResult(true);
            });

        var deltas = new List<string>();
        var res = await engine.RunAsync(
            "proj1",
            _tempRoot,
            WorkMode.Plan,
            ExecutionBackend.LocalCore,
            "Plan refactor",
            "local_key_1",
            chunk =>
            {
                deltas.Add(chunk);
                return ValueTask.CompletedTask;
            });

        Assert.True(res.Ok);
        Assert.Equal("tinadec_core", engine.LastExecutionRoute);
        Assert.Equal("22222222-2222-2222-2222-222222222222", res.SessionRef);
        Assert.Contains("Plan approved and ready.", string.Concat(deltas));
        Assert.True(promptedApproval);
        Assert.True(approvalDecided);

        var sessions = await engine.ListCoreSessionsAsync();
        Assert.Single(sessions);
        var messages = await engine.GetCoreSessionMessagesAsync("22222222-2222-2222-2222-222222222222");
        Assert.Equal(2, messages.Count);
    }

    [Theory]
    [InlineData("{\"kind\":\"done\",\"finish_reason\":\"cancelled\"}", "cancelled")]
    [InlineData("{\"kind\":\"answer.delta\",\"delta\":\"partial\"}", "core_stream_incomplete")]
    [InlineData("{\"kind\":\"context_conflict\",\"finish_reason\":\"stale\"}", "core_stream_incomplete")]
    public async Task NodeMode_DoesNotReportCancelledOrTruncatedStreamAsSuccess(string frame, string errorCode)
    {
        var handler = new MockHttpHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/api/v1/health" => JsonResp("""{"status":"ok"}"""),
            "/api/v1/agent-modes" => JsonResp("""[{"slug":"review","latest_published_mode_version_id":"mv_review"}]"""),
            var path when path.EndsWith("/interactions", StringComparison.Ordinal) => JsonResp("""{"run_id":"run_1"}"""),
            "/api/v1/runs/run_1/stream" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"data: {frame}\n\n", Encoding.UTF8, "text/event-stream"),
            },
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var http = new HttpClient(handler);
        var engine = CreateNodeEngine(http);
        var result = await engine.ExecuteModeAsync(NodeDispatch("review"), _tempRoot, _ => ValueTask.CompletedTask, UnexpectedPermission);
        Assert.False(result.Ok);
        Assert.Equal(errorCode, result.ErrorCode);
        var request = Assert.Single(handler.Requests, r => r.Url.EndsWith("/interactions", StringComparison.Ordinal));
        Assert.Equal("mv_review", JsonElement.Parse(request.Body!).GetProperty("mode_version_id").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NodeMode_AdvertisesAndRunsPublishedCustomSlug(bool slugInVersionField)
    {
        const string version = "1f77351d-273e-4038-92c3-0313b019c15d";
        var handler = new MockHttpHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/api/v1/health" => JsonResp("""{"status":"ok"}"""),
            "/api/v1/agent-modes" => JsonResp($$"""
                [
                  {"slug":"solo","status":"published","latest_published_mode_version_id":null},
                  {"slug":"draft","status":"draft","latest_published_mode_version_id":"old"},
                  {"slug":"disabled","pack_disabled":true,"latest_published_mode_version_id":"disabled-id"},
                  {"slug":"retired","archived_at":"2026-01-01","latest_published_mode_version_id":"retired-id"},
                  {"slug":"team-review","display_name":"Team audit","status":"published","orchestration_tier":"graph","latest_published_mode_version_id":"{{version}}"}
                ]
                """),
            var path when path.EndsWith("/interactions", StringComparison.Ordinal) => JsonResp("""{"run_id":"audit"}"""),
            "/api/v1/runs/audit/stream" => Sse("data: {\"kind\":\"done\"}\n\n"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var http = new HttpClient(handler);
        var engine = CreateNodeEngine(http);
        var mode = Assert.Single(await engine.ListModesAsync());
        Assert.Equal(version, mode.ModeVersionId);
        Assert.Equal("team-review", mode.Slug);
        Assert.Equal("Team audit", mode.DisplayName);
        Assert.Equal("graph", mode.RuntimePolicy);

        var dispatch = slugInVersionField
            ? NodeDispatch("") with { ModeVersionId = " TEAM-REVIEW " }
            : NodeDispatch(mode.Slug);
        var result = await engine.ExecuteModeAsync(dispatch, _tempRoot, _ => ValueTask.CompletedTask, UnexpectedPermission);
        Assert.True(result.Ok);
        var request = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post);
        Assert.Equal(version, JsonElement.Parse(request.Body!).GetProperty("mode_version_id").GetString());
    }

    [Fact]
    public async Task NodeMode_PinsHistoricalVersionForNewSessionAndInteraction()
    {
        const string selected = "9d6251d0-b3d9-4c60-a0f6-44010a6c8131";
        var handler = new MockHttpHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/api/v1/health" => JsonResp("""{"status":"ok"}"""),
            "/api/v1/agent-modes" => JsonResp("""[{"slug":"plan","latest_published_mode_version_id":"1f77351d-273e-4038-92c3-0313b019c15d"}]"""),
            "/api/v1/sessions" => JsonResp("""{"id":"session"}"""),
            "/api/v1/sessions/session/interactions" => JsonResp("""{"run_id":"pinned"}"""),
            "/api/v1/runs/pinned/stream" => Sse("data: {\"kind\":\"done\"}\n\n"),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var http = new HttpClient(handler);
        var dispatch = NodeDispatch("plan") with
        {
            DispatchId = "25af7bfe-048f-4a3f-b6ba-515df59c7271",
            ModeVersionId = selected, OfficeSessionId = null, ProjectId = "11111111-1111-1111-1111-111111111111",
        };
        var result = await CreateNodeEngine(http).ExecuteModeAsync(dispatch, _tempRoot, _ => ValueTask.CompletedTask, UnexpectedPermission);
        Assert.True(result.Ok);
        foreach (var suffix in new[] { "/sessions", "/interactions" })
        {
            var request = Assert.Single(handler.Requests, r => r.Url.EndsWith(suffix, StringComparison.Ordinal));
            Assert.Equal(selected, JsonElement.Parse(request.Body!).GetProperty("mode_version_id").GetString());
        }
    }

    [Fact]
    public async Task NodeMode_CatalogFailureDoesNotStartADefaultModeOrAdvertiseIt()
    {
        var calls = 0;
        var handler = new MockHttpHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/health") return JsonResp("""{"status":"ok"}""");
            if (path == "/api/v1/agent-modes")
            {
                calls++;
                return calls == 1
                    ? JsonResp("""[{"slug":"plan","status":"published","latest_published_mode_version_id":"1f77351d-273e-4038-92c3-0313b019c15d"}]""")
                    : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            }
            throw new InvalidOperationException(path);
        });
        using var http = new HttpClient(handler);
        var engine = CreateNodeEngine(http);
        var advertised = Assert.Single(await engine.ListModesAsync());
        Assert.Equal("plan", advertised.Slug);
        var lost = await engine.TryListModesAsync();
        Assert.False(lost.Available);
        var result = await engine.ExecuteModeAsync(NodeDispatch("plan"), _tempRoot, _ => ValueTask.CompletedTask, UnexpectedPermission);
        Assert.Equal("core_unavailable", result.ErrorCode);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Theory]
    [InlineData("review", null)]
    [InlineData("not-a-review-mode", null)]
    [InlineData("plan", "mode:plan:v1")]
    [InlineData("plan", "draft")]
    public async Task NodeMode_UnavailableSelectionDoesNotStartDefaultMode(string slug, string? version)
    {
        var handler = new MockHttpHandler((req, _) => req.RequestUri!.AbsolutePath == "/api/v1/health"
            ? JsonResp("""{"status":"ok"}""") : JsonResp("""
                [{"slug":"plan","display_name":"Review","latest_published_mode_version_id":"mv_plan"},
                 {"slug":"draft","status":"draft","latest_published_mode_version_id":"old"}]
                """));
        using var http = new HttpClient(handler);
        var dispatch = NodeDispatch(slug) with { ModeVersionId = version };
        var result = await CreateNodeEngine(http).ExecuteModeAsync(dispatch, _tempRoot, _ => ValueTask.CompletedTask, UnexpectedPermission);
        Assert.Equal("mode_not_found", result.ErrorCode);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task NodeMode_CancellationStopsTheAdmittedCoreRun()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var handler = new MockHttpHandler((req, _) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/health") return JsonResp("""{"status":"ok"}""");
            if (path == "/api/v1/agent-modes") return JsonResp("""[{"slug":"team","latest_published_mode_version_id":"mv_team"}]""");
            if (path.EndsWith("/interactions", StringComparison.Ordinal)) return JsonResp("""{"run_id":"run_42"}""");
            if (path == "/api/v1/runs/run_42/stream")
            {
                stop.Cancel();
                stop.Token.ThrowIfCancellationRequested();
            }
            return JsonResp("""{"accepted":true}""");
        });
        using var http = new HttpClient(handler);
        var engine = CreateNodeEngine(http);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            engine.ExecuteModeAsync(NodeDispatch("team"), _tempRoot, _ => ValueTask.CompletedTask, UnexpectedPermission, stop.Token));
        var control = Assert.Single(handler.Requests, r => r.Url.EndsWith("/api/v1/runs/run_42/control", StringComparison.Ordinal));
        Assert.Equal("cancel", JsonElement.Parse(control.Body!).GetProperty("action").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NodeMode_CancellationDuringSubmitStopsOnlyThisAdmission(bool responseInterrupted)
    {
        using var stop = new CancellationTokenSource();
        var dispatch = NodeDispatch("team");
        string? requestId = null;
        var handler = new MockHttpHandler((req, body) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/health") return JsonResp("""{"status":"ok"}""");
            if (path == "/api/v1/agent-modes") return JsonResp("""[{"slug":"team","latest_published_mode_version_id":"mv_team"}]""");
            if (path.EndsWith("/interactions", StringComparison.Ordinal))
            {
                var interaction = JsonElement.Parse(body!);
                Assert.Equal("parallel", interaction.GetProperty("dispatch_mode").GetString());
                requestId = interaction.GetProperty("client_request_id").GetString();
                Assert.False(string.IsNullOrEmpty(requestId));
                stop.Cancel();
                if (responseInterrupted) throw new HttpRequestException("Connection closed after admission.");
                return JsonResp("""{"run_id":"mine"}""");
            }
            if (path == $"/api/v1/sessions/{dispatch.OfficeSessionId}/ingress/{requestId}")
                return JsonResp($$"""
                    {"found":true,"stage":"processed","session_id":"{{dispatch.OfficeSessionId}}","client_request_id":"{{requestId}}","run_id":"mine"}
                    """);
            if (path == "/api/v1/runs/mine/control") return JsonResp("""{"accepted":true}""");
            throw new InvalidOperationException($"Unexpected request: {path}");
        });
        using var http = new HttpClient(handler);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateNodeEngine(http).ExecuteModeAsync(
            dispatch, _tempRoot, _ => ValueTask.CompletedTask, UnexpectedPermission, stop.Token));
        var control = Assert.Single(handler.Requests, r => r.Url.EndsWith("/runs/mine/control", StringComparison.Ordinal));
        Assert.Equal("cancel", JsonElement.Parse(control.Body!).GetProperty("action").GetString());
    }

    [Fact]
    public async Task NodeMode_RoutesOnlyOwnPendingAndInlineApprovalsOnceAndHonorsDenial()
    {
        var dispatch = NodeDispatch("review");
        var handler = new MockHttpHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/api/v1/health" => JsonResp("""{"status":"ok"}"""),
            "/api/v1/agent-modes" => JsonResp("""[{"slug":"review","latest_published_mode_version_id":"mv_review"}]"""),
            var path when path.EndsWith("/interactions", StringComparison.Ordinal) => JsonResp("""{"run_id":"mine"}"""),
            "/api/v1/runs/mine/stream" => Sse("""
                data: {"kind":"awaiting_approval","run_id":"mine"}

                data: {"kind":"approval.requested","approval_id":"already-seen"}

                data: {"kind":"approval.requested","approval_id":"foreign","run_id":"elsewhere"}

                data: {"kind":"approval.requested","approval_id":"new","title":"Read","summary":"Read index"}

                data: {"kind":"done"}
                """),
            "/api/v1/approvals" => JsonResp($$"""
                [
                  {"id":"wrong-session","session_id":"different","run_id":"mine","status":"pending"},
                  {"id":"wrong-run","session_id":"{{dispatch.OfficeSessionId}}","run_id":"other","status":"pending"},
                  {"id":"settled","session_id":"{{dispatch.OfficeSessionId}}","run_id":"mine","status":"approved"},
                  {"id":"already-seen","session_id":"{{dispatch.OfficeSessionId}}","run_id":"mine","status":"pending","tool_id":"shell","summary":"Run command","arguments":"deploy"}
                ]
                """),
            var path when path.EndsWith("/decision", StringComparison.Ordinal) => JsonResp("""{"ok":true}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var http = new HttpClient(handler);
        var engine = CreateNodeEngine(http);
        engine.SetApprovalHandler((_, _) => throw new InvalidOperationException("Node gates must not reuse the TUI handler."));
        var prompts = new List<ExternalAgentPermissionRequest>();
        var result = await engine.ExecuteModeAsync(dispatch, _tempRoot, _ => ValueTask.CompletedTask, (prompt, _) =>
        {
            prompts.Add(prompt);
            return Task.FromResult(prompt.Title == "Read");
        });
        Assert.True(result.Ok);
        Assert.Collection(prompts,
            gate =>
            {
                Assert.Equal("tool_approval", gate.GateKind);
                Assert.Equal("shell", gate.Title);
                Assert.Contains("deploy", gate.Summary);
            },
            gate => Assert.Equal("Read index", gate.Summary));
        var interaction = Assert.Single(handler.Requests, r => r.Url.EndsWith("/interactions", StringComparison.Ordinal));
        Assert.Equal("ask", JsonElement.Parse(interaction.Body!).GetProperty("permission_mode").GetString());
        var pending = Assert.Single(handler.Requests, r => r.Url.Contains("/approvals?", StringComparison.Ordinal));
        Assert.Contains($"session_id={dispatch.OfficeSessionId}", pending.Url);
        Assert.Contains("run_id=mine", pending.Url);
        Assert.Collection(handler.Requests.Where(r => r.Url.EndsWith("/decision", StringComparison.Ordinal)),
            r =>
            {
                Assert.EndsWith("/already-seen/decision", r.Url);
                Assert.Equal("rejected", JsonElement.Parse(r.Body!).GetProperty("decision").GetString());
            },
            r =>
            {
                Assert.EndsWith("/new/decision", r.Url);
                Assert.Equal("approved", JsonElement.Parse(r.Body!).GetProperty("decision").GetString());
            });
    }

    [Fact]
    public async Task NodeMode_DecisionFailureStopsRunInsteadOfReportingSuccess()
    {
        var handler = new MockHttpHandler((req, _) => req.RequestUri!.AbsolutePath switch
        {
            "/api/v1/health" => JsonResp("""{"status":"ok"}"""),
            "/api/v1/agent-modes" => JsonResp("""[{"slug":"team","latest_published_mode_version_id":"mv_team"}]"""),
            var path when path.EndsWith("/interactions", StringComparison.Ordinal) => JsonResp("""{"run_id":"blocked"}"""),
            "/api/v1/runs/blocked/stream" => Sse("""
                data: {"kind":"approval.requested","approval_id":"gate"}
                data: {"kind":"done"}
                """),
            "/api/v1/approvals/gate/decision" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            "/api/v1/runs/blocked/control" => JsonResp("""{"accepted":true}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound),
        });
        using var http = new HttpClient(handler);
        var result = await CreateNodeEngine(http).ExecuteModeAsync(
            NodeDispatch("team"), _tempRoot, _ => ValueTask.CompletedTask, (_, _) => Task.FromResult(false));
        Assert.Equal("core_approval_failed", result.ErrorCode);
        var control = Assert.Single(handler.Requests, r => r.Url.EndsWith("/runs/blocked/control", StringComparison.Ordinal));
        Assert.Equal("cancel", JsonElement.Parse(control.Body!).GetProperty("action").GetString());
    }

    private static Task<bool> UnexpectedPermission(ExternalAgentPermissionRequest request, CancellationToken _) =>
        throw new InvalidOperationException($"Unexpected approval: {request.Title}");

    private static HttpResponseMessage Sse(string frames) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(frames, Encoding.UTF8, "text/event-stream"),
    };

    private static SessionDispatchPayload NodeDispatch(string slug) => new()
    {
        DispatchId = "dispatch", ProjectId = "project", ExecutorKind = "tinadec_mode", ModeSlug = slug,
        OfficeSessionId = "22222222-2222-2222-2222-222222222222", Text = "Check code",
    };

    private static HeadlessCoreEngine CreateNodeEngine(HttpClient http) => new(
        SandboxedToolHost.CreateDefault(), options: new HeadlessCoreOptions { CoreUrlOverride = "http://127.0.0.1:49123" },
        httpClient: http, envReader: _ => null);

    [Fact]
    public async Task TerminalCoreHost_StartsEmbeddedTinadecCoreAspNetCore_AndAnswersHealthAndSessions()
    {
        var coreData = Path.Combine(_tempRoot, "embedded-core-data");
        await using var coreHost = new TerminalCoreHost(coreData);
        var url = await coreHost.StartAsync();

        Assert.StartsWith("http://127.0.0.1:", url, StringComparison.Ordinal);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        var bridge = new LocalCoreBridgeClient(http, _ => null, coreUrlOverride: url);
        var discovered = await bridge.TryDiscoverHealthyCoreAsync();
        Assert.NotNull(discovered);
        Assert.Equal(url.TrimEnd('/'), discovered!.BaseUrl);

        // Verify sessions endpoint is live on the embedded TinadecCore SQLite database
        var sessions = await bridge.ListSessionsAsync(discovered);
        Assert.NotNull(sessions);
    }

    [Fact]
    public async Task HeadlessCoreEngine_ReturnsCoreUnavailable_WhenNoCoreReachable()
    {
        var host = SandboxedToolHost.CreateDefault();
        var engine = new HeadlessCoreEngine(
            host,
            options: new HeadlessCoreOptions { DisableCoreDiscovery = true },
            envReader: _ => null);

        var res = await engine.RunAsync(
            "proj1",
            _tempRoot,
            WorkMode.Solo,
            ExecutionBackend.LocalCore,
            "Hello",
            "s1",
            _ => ValueTask.CompletedTask);

        Assert.False(res.Ok);
        Assert.Equal("core_unavailable", res.ErrorCode);
    }

    private static HttpResponseMessage JsonResp(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
