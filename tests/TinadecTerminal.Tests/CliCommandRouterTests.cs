using System.Net;
using System.Text;
using TinadecTerminal.Cli;
using TinadecTerminal.Pairing;
using TinadecTerminal.Probe;
using TinadecTerminal.Security;

namespace TinadecTerminal.Tests;

public sealed class CliCommandRouterTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _configPath;

    public CliCommandRouterTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"tinadec_cli_router_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _configPath = Path.Combine(_tempDir, "config.json");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    private sealed class StubRunner : ICommandRunner
    {
        public Task<CommandRunResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => Task.FromResult(fileName == "dotnet" ? new CommandRunResult(0, "11.0.101", "") : new CommandRunResult(-1, "", "not found", NotFound: true));
    }

    [Fact]
    public void CliArgs_ParsesJoinNodeStatusProbeAndTui()
    {
        var join = CliArgs.Parse(["join", "PAIR-999", "--hand", "--preset", "personal-peer", "--strict"]);
        Assert.Null(join.Error);
        Assert.Equal("join", join.Command);
        Assert.Equal("PAIR-999", join.PositionalArg);
        Assert.Equal("hand", join.Ring);
        Assert.Equal(AccessPresetKind.PersonalPeer, join.Preset);
        Assert.True(join.StrictOptIn);

        var node = CliArgs.Parse(["node", "--hand"]);
        Assert.Null(node.Error);
        Assert.Equal("node", node.Command);
        Assert.Equal("hand", node.Ring);

        var defaultCmd = CliArgs.Parse([]);
        Assert.Equal("tui", defaultCmd.Command);

        var badPreset = CliArgs.Parse(["join", "ABC", "--preset", "nonexistent"]);
        Assert.NotNull(badPreset.Error);
    }

    [Fact]
    public async Task CommandRouter_JoinOfflineStatusAndProbeWorkCleanly()
    {
        var wsDir = Path.Combine(_tempDir, "my-workspace");
        Directory.CreateDirectory(wsDir);

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var store = new NodeConfigStore(_configPath);
        var router = new CommandRouter(
            configStore: store,
            prober: new EnvironmentProber(new StubRunner()),
            stdin: new StringReader("/quit\n"),
            stdout: stdout,
            stderr: stderr);

        // 1. Offline join with preset
        var joinExit = await router.ExecuteAsync(["join", "CODE123", "--hand", "--preset", "team-shared", "--workspace", wsDir, "--offline"]);
        Assert.Equal(0, joinExit);
        Assert.Contains("ring=hand, preset=team-shared", stdout.ToString());
        Assert.EndsWith("/ws/v1/office-bridge", store.Load().WsUrl, StringComparison.Ordinal);

        // 2. Status JSON redacts node_token
        stdout.GetStringBuilder().Clear();
        var statusExit = await router.ExecuteAsync(["status", "--json"]);
        Assert.Equal(0, statusExit);
        var statusJson = stdout.ToString();
        Assert.Contains("***redacted***", statusJson);
        Assert.Contains("team-shared", statusJson);

        // 3. Probe JSON returns structured probe snapshot
        stdout.GetStringBuilder().Clear();
        var probeExit = await router.ExecuteAsync(["probe", "--json"]);
        Assert.Equal(0, probeExit);
        Assert.Contains("11.0.101", stdout.ToString());

        // 4. TUI starts and exits cleanly on /quit
        stdout.GetStringBuilder().Clear();
        var tuiExit = await router.ExecuteAsync(["tui", "--workspace", wsDir]);
        Assert.Equal(0, tuiExit);
        Assert.Contains("TinadecTerminal (Full Profile)", stdout.ToString());
    }

    private sealed class CapturingHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(responder(request));
        }
    }

    [Fact]
    public async Task PairingClient_PostsToOfficeBridgePairEndpoint()
    {
        var handler = new CapturingHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"node_id":"ofn_123456","node_token":"oft_secret_token","space_id":"chn_1","space_name":"Main","ws_url":"ws://127.0.0.1:8080/ws/v1/office-bridge","heartbeat_interval_ms":25000}""",
                Encoding.UTF8,
                "application/json"),
        });

        using var httpClient = new HttpClient(handler);
        var client = new PairingClient(httpClient);
        var probe = await new EnvironmentProber(new StubRunner()).ProbeAsync();

        var paired = await client.PairAsync("http://127.0.0.1:8080/", "TND-CODE-1234", "workstation", "hand", probe);

        Assert.NotNull(handler.LastRequest);
        Assert.Equal(HttpMethod.Post, handler.LastRequest!.Method);
        Assert.Equal("http://127.0.0.1:8080/api/v1/office-bridge/pair", handler.LastRequest.RequestUri?.ToString());
        Assert.Equal("ofn_123456", paired.NodeId);
        Assert.Equal("ws://127.0.0.1:8080/ws/v1/office-bridge", paired.WsUrl);
    }

    [Fact]
    public async Task CommandRouter_WorkspaceAddListRemoveAndDaemonStatusWork()
    {
        var wsDir = Path.Combine(_tempDir, "proj-demo");
        Directory.CreateDirectory(wsDir);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var store = new NodeConfigStore(_configPath);
        var daemonMgr = new DaemonManager(Path.Combine(_tempDir, "daemon-home"));

        var router = new CommandRouter(
            configStore: store,
            prober: new EnvironmentProber(new StubRunner()),
            stdout: stdout,
            stderr: stderr,
            daemonManager: daemonMgr);

        Assert.Equal(0, await router.ExecuteAsync(["workspace", "add", wsDir, "--id", "demo"]));
        Assert.Contains("Authorized workspace 'demo'", stdout.ToString());

        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await router.ExecuteAsync(["workspace", "ls"]));
        Assert.Contains("demo", stdout.ToString());

        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await router.ExecuteAsync(["workspace", "rm", "demo"]));
        Assert.Contains("Removed 1", stdout.ToString());

        stdout.GetStringBuilder().Clear();
        Assert.Equal(1, await router.ExecuteAsync(["daemon", "status"]));
        Assert.Contains("stopped", stdout.ToString());
    }
}
