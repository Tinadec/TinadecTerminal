using System.Net;
using System.Text;
using TinadecTerminal.Cli;
using TinadecTerminal.ExternalAgents;
using TinadecTerminal.Full;
using TinadecTerminal.Tools;

namespace TinadecTerminal.Tests;

public sealed class ProviderProxyAndTuiTests
{
    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(handler(request));
        }
    }

    [Fact]
    public async Task ProviderProxyClient_StreamsSseDeltasWithHeaderBearerAuth()
    {
        var sseBody = string.Join('\n',
            "data: {\"delta\":\"Hello \"}",
            "data: {\"delta\":\"from primary machine!\"}",
            "data: {\"done\":true}");

        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream"),
        });

        var client = new ProviderProxyClient("https://office.local", "node_tok_abc", new HttpClient(handler));
        var deltas = new List<string>();
        var res = await client.StreamCompletionAsync(
            new ProviderProxyChatRequest { Mode = "team", ProjectId = "p1", Prompt = "Design API" },
            chunk =>
            {
                deltas.Add(chunk);
                return ValueTask.CompletedTask;
            });

        Assert.True(res.Ok);
        Assert.Equal("Hello from primary machine!", res.Content);
        Assert.Equal(2, deltas.Count);
        Assert.Equal("Bearer", handler.LastRequest!.Headers.Authorization!.Scheme);
        Assert.Equal("node_tok_abc", handler.LastRequest.Headers.Authorization.Parameter);
    }

    [Fact]
    public void ProviderProxyClient_RejectsTokenInQueryString()
    {
        Assert.Throws<UnauthorizedAccessException>(() =>
            new ProviderProxyClient("https://office.local/proxy?token=leaked", "node_tok_abc"));
    }

    [Fact]
    public async Task TuiStateController_SupportsProjectsAllSevenModesCoreSessionsBackendSwitchAndGatePrompt()
    {
        var coreHandler = new StubHttpHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/health")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"ok"}""", Encoding.UTF8, "application/json") };
            if (path == "/api/v1/agent-modes")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") };
            if (path == "/api/v1/projects")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"11111111-1111-1111-1111-111111111111"}""", Encoding.UTF8, "application/json") };
            if (req.Method == HttpMethod.Post && path == "/api/v1/sessions")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"33333333-3333-3333-3333-333333333333","title":"TUI"}""", Encoding.UTF8, "application/json") };
            if (req.Method == HttpMethod.Get && path == "/api/v1/sessions")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""[{"id":"33333333-3333-3333-3333-333333333333","title":"TUI","lifecycle_status":"active"}]""", Encoding.UTF8, "application/json") };
            if (path.EndsWith("/messages", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""[{"role":"user","content":"Hi"},{"role":"assistant","content":"Welcome back"}]""", Encoding.UTF8, "application/json") };
            if (path.EndsWith("/interactions", StringComparison.Ordinal))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"run_id":"r1","turn_id":"t1"}""", Encoding.UTF8, "application/json") };
            if (path == "/api/v1/runs/r1/stream")
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: {\"kind\":\"answer.delta\",\"delta\":\"Core output\"}\ndata: {\"kind\":\"run.completed\",\"finish_reason\":\"stop\"}\n", Encoding.UTF8, "text/event-stream") };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json") };
        });

        var proxyHandler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("data: {\"delta\":\"Proxied plan output\"}\ndata: {\"done\":true}\n", Encoding.UTF8, "text/event-stream"),
        });

        var tempWorkspace = Path.Combine(Path.GetTempPath(), "tinadec_tui_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempWorkspace);
        try
        {
            var proxy = new ProviderProxyClient("https://office.local", "node_tok_abc", new HttpClient(proxyHandler));
            var engine = new HeadlessCoreEngine(
                SandboxedToolHost.CreateDefault(),
                proxy,
                options: new HeadlessCoreOptions { CoreUrlOverride = "http://127.0.0.1:49999" },
                httpClient: new HttpClient(coreHandler),
                envReader: _ => null);

            var controller = new TuiStateController(
                [
                    new ProjectEntry("p1", "TinadecTerminal", tempWorkspace),
                    new ProjectEntry("p2", "TinadecDenv", tempWorkspace),
                ],
                engine,
                ExecutionBackend.LocalCore,
                ExternalAgentRegistry.CreateDefault(),
                new DaemonManager(tempWorkspace));

            Assert.Equal("TinadecTerminal", controller.ActiveProject!.Name);
            Assert.True(controller.SelectProject("TinadecDenv"));
            Assert.Equal("TinadecDenv", controller.ActiveProject!.Name);

            foreach (var modeName in new[] { "Solo", "Plan", "Team", "Spec", "Review", "Correction", "ArtEx" })
            {
                var resp = await controller.HandleInputAsync($"/mode {modeName}");
                Assert.Contains(modeName, resp);
                Assert.Equal(modeName, controller.ActiveMode.ToString());
            }

            // LocalCore execution hits TinadecCore HTTP/SSE backend
            var coreOut = await controller.HandleInputAsync("Inspect architecture");
            Assert.Contains("Core output", coreOut);
            Assert.Equal("33333333-3333-3333-3333-333333333333", controller.SessionId);

            // /sessions & /resume
            var sessionsList = await controller.HandleInputAsync("/sessions");
            Assert.Contains("33333333-3333-3333-3333-333333333333", sessionsList);
            var resumed = await controller.HandleInputAsync("/resume last");
            Assert.Contains("Resumed Core session", resumed);
            Assert.Contains(controller.Messages, m => m.Content == "Welcome back");

            // Switch to ProviderProxy (zero local LLM key)
            Assert.Contains("ProviderProxy", await controller.HandleInputAsync("/backend proxy"));
            var proxiedOut = await controller.HandleInputAsync("Draft plan");
            Assert.Equal("Proxied plan output", proxiedOut);

            // Gate prompt nonce enforcement + approval
            controller.RaiseGatePrompt("gate_9", "diff_approval", "Apply patch", "2 files", "nonce_xyz");
            Assert.Null(controller.DecidePendingGate(approved: true, expectedNonce: "wrong_nonce"));
            Assert.NotNull(controller.PendingGate);
            var approved = await controller.HandleInputAsync("y");
            Assert.Contains("Approved gate gate_9", approved);
            Assert.Null(controller.PendingGate);
        }
        finally
        {
            Directory.Delete(tempWorkspace, recursive: true);
        }
    }
}
