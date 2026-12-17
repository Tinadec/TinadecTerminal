using System.Net;
using System.Text;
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
    public async Task TuiStateController_SupportsProjectsAllSevenModesBackendSwitchStreamingAndGatePrompt()
    {
        var sseBody = "data: {\"delta\":\"Proxied plan output\"}\ndata: {\"done\":true}\n";
        var handler = new StubHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sseBody, Encoding.UTF8, "text/event-stream"),
        });

        var tempWorkspace = Path.Combine(Path.GetTempPath(), "tinadec_tui_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempWorkspace);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(tempWorkspace, "README.md"), "# Tinadec Demo\nArchitecture overview.\n");

            var proxy = new ProviderProxyClient("https://office.local", "node_tok_abc", new HttpClient(handler));
            var engine = new HeadlessCoreEngine(
                SandboxedToolHost.CreateDefault(),
                proxy,
                options: new HeadlessCoreOptions { DisableCoreDiscovery = true },
                envReader: _ => null);

            var controller = new TuiStateController(
                [
                    new ProjectEntry("p1", "TinadecTerminal", tempWorkspace),
                    new ProjectEntry("p2", "TinadecDenv", tempWorkspace),
                ],
                engine,
                ExecutionBackend.LocalCore);

            // Project selection
            Assert.Equal("TinadecTerminal", controller.ActiveProject!.Name);
            Assert.True(controller.SelectProject("TinadecDenv"));
            Assert.Equal("TinadecDenv", controller.ActiveProject!.Name);

            // All 7 work modes supported
            foreach (var modeName in new[] { "Solo", "Plan", "Team", "Spec", "Review", "Correction", "ArtEx" })
            {
                var resp = await controller.HandleInputAsync($"/mode {modeName}");
                Assert.Contains(modeName, resp);
                Assert.Equal(modeName, controller.ActiveMode.ToString());
            }

            // LocalCore offline execution runs real workspace inspection and streams into message history
            var localDeltas = new List<string>();
            var localSummary = await controller.HandleInputAsync("Inspect README.md architecture", chunk =>
            {
                localDeltas.Add(chunk);
                return ValueTask.CompletedTask;
            });
            Assert.Contains("LocalWorkspaceWorkflow", localSummary);
            Assert.Contains("README.md", localSummary);
            Assert.NotEmpty(localDeltas);
            Assert.False(controller.IsStreaming);

            // Explicit tool slash command works directly in TUI
            var readOutput = await controller.HandleInputAsync("/read README.md");
            Assert.Contains("Architecture overview.", readOutput);

            // Switch to ProviderProxy zero-key backend
            var switchResp = await controller.HandleInputAsync("/backend proxy");
            Assert.Contains("ProviderProxy", switchResp);
            Assert.Equal(ExecutionBackend.ProviderProxy, controller.Backend);

            var proxySummary = await controller.HandleInputAsync("Summarize PR");
            Assert.Equal("Proxied plan output", proxySummary);

            // Gate approval prompt with nonce verification
            controller.RaiseGatePrompt("gate_99", "tool_approval", "Run migration", "Apply schema v4", "nonce_xyz");
            Assert.NotNull(controller.PendingGate);
            Assert.Null(controller.DecidePendingGate(approved: true, expectedNonce: "wrong_nonce"));
            Assert.NotNull(controller.PendingGate);

            var approvedMsg = await controller.HandleInputAsync("y");
            Assert.Contains("Approved gate gate_99", approvedMsg);
            Assert.Null(controller.PendingGate);

            // Quit command
            await controller.HandleInputAsync("/quit");
            Assert.True(controller.ShouldExit);
        }
        finally
        {
            if (Directory.Exists(tempWorkspace))
                Directory.Delete(tempWorkspace, recursive: true);
        }
    }

    [Fact]
    public async Task InteractiveTuiApp_RunsEndToEndOverTextStreams()
    {
        var engine = new HeadlessCoreEngine(SandboxedToolHost.CreateDefault());
        var controller = new TuiStateController([new ProjectEntry("p1", "DemoRepo", Path.GetTempPath())], engine);

        using var reader = new StringReader("/mode Review\n/status\n/quit\n");
        using var writer = new StringWriter();
        var app = new InteractiveTuiApp(controller, reader, writer);

        var exitCode = await app.RunAsync();
        var output = writer.ToString();

        Assert.Equal(0, exitCode);
        Assert.Contains("TinadecTerminal (Full Profile)", output);
        Assert.Contains("Switched mode to Review", output);
        Assert.Contains("Mode=Review", output);
    }
}
