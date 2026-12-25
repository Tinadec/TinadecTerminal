using System.Net;
using System.Text;
using System.Text.Json;
using TinadecTerminal.Bus;
using TinadecTerminal.Cli;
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
        var result = await engine.ExecuteModeAsync(NodeDispatch("review"), _tempRoot, _ => ValueTask.CompletedTask);
        Assert.False(result.Ok);
        Assert.Equal(errorCode, result.ErrorCode);
        var request = Assert.Single(handler.Requests, r => r.Url.EndsWith("/interactions", StringComparison.Ordinal));
        Assert.Equal("mv_review", JsonElement.Parse(request.Body!).GetProperty("mode_version_id").GetString());
    }

    [Theory]
    [InlineData("review")]
    [InlineData("not-a-review-mode")]
    public async Task NodeMode_UnavailableSelectionDoesNotStartDefaultMode(string selection)
    {
        var handler = new MockHttpHandler((req, _) => req.RequestUri!.AbsolutePath == "/api/v1/health"
            ? JsonResp("""{"status":"ok"}""") : JsonResp("[]"));
        using var http = new HttpClient(handler);
        var result = await CreateNodeEngine(http).ExecuteModeAsync(NodeDispatch(selection), _tempRoot, _ => ValueTask.CompletedTask);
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
            engine.ExecuteModeAsync(NodeDispatch("team"), _tempRoot, _ => ValueTask.CompletedTask, stop.Token));
        var control = Assert.Single(handler.Requests, r => r.Url.EndsWith("/api/v1/runs/run_42/control", StringComparison.Ordinal));
        Assert.Equal("cancel", JsonElement.Parse(control.Body!).GetProperty("action").GetString());
    }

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
