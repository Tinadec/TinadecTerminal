using System.Net;
using System.Net.Sockets;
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
    public async Task PairingClient_AcceptsRealDenvPairJsonOverLoopbackHttp()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var body = """{"node_id":"ofn_loop","node_token":"oft_loop_token","space_id":"chn_loop","space_name":"Loop","ws_url":"/ws/v1/office-bridge","heartbeat_interval_ms":15000}""";
        var server = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync();
            await using var stream = tcp.GetStream();
            var request = await ReadHttpRequestAsync(stream);
            var responseBody = Encoding.UTF8.GetBytes(body);
            var header = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {responseBody.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(header);
            await stream.WriteAsync(responseBody);
            return request;
        });

        var client = new PairingClient();
        var probe = await new EnvironmentProber(new StubRunner()).ProbeAsync();
        var paired = await client.PairAsync($"http://127.0.0.1:{port}", "tnd-code 1234", "workstation", "hand", probe);
        var requestText = await server;

        Assert.Contains("POST /api/v1/office-bridge/pair", requestText);
        var jsonStart = requestText.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        var json = requestText[(jsonStart + 4)..].Replace(" ", string.Empty);
        Assert.Contains("\"code\":\"TND-CODE1234\"", json);
        Assert.Contains("\"node_kind\":\"hand\"", json);
        Assert.Contains("\"protocol_version\":4", json);
        Assert.Equal("ofn_loop", paired.NodeId);
        Assert.Equal("oft_loop_token", paired.NodeToken);
        Assert.Equal(15_000, paired.HeartbeatIntervalMs);
        Assert.Equal($"ws://127.0.0.1:{port}/ws/v1/office-bridge", paired.WsUrl);
        listener.Stop();
    }

    private static async Task<string> ReadHttpRequestAsync(NetworkStream stream)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[1024];
        while (true)
        {
            var read = await stream.ReadAsync(buffer);
            if (read == 0)
                break;
            ms.Write(buffer, 0, read);
            var text = Encoding.UTF8.GetString(ms.ToArray());
            var headerEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (headerEnd < 0)
                continue;
            var length = 0;
            foreach (var line in text[..headerEnd].Split("\r\n"))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase)
                    && int.TryParse(line.AsSpan(15).Trim(), out var parsed))
                {
                    length = parsed;
                }
            }

            if (text.Length >= headerEnd + 4 + length)
                return text;
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    [Fact]
    public async Task StrictAttachRejectsLegacyAndRelaxedDaemonsWithoutReplacingThem()
    {
        var daemon = new DaemonManager(_tempDir);
        var store = new NodeConfigStore(_configPath);
        var output = new StringWriter();
        var errors = new StringWriter();
        var router = new CommandRouter(configStore: store, daemonManager: daemon, stdout: output, stderr: errors);
        var pid = Environment.ProcessId;
        File.WriteAllText(daemon.ManifestPath, $$"""{"schema":"{{DaemonManager.ManifestSchema}}","pid":{{pid}}}""");
        Assert.Equal(1, await router.ExecuteAsync(["daemon", "start", "--strict"]));
        Assert.Contains("daemon start --strict", errors.ToString());
        Assert.DoesNotContain("already running", output.ToString());
        var existing = Assert.IsType<DaemonDiscoveryManifest>(daemon.ReadManifest());
        Assert.Equal(pid, existing.Pid);
        Assert.Equal(0, await router.ExecuteAsync(["daemon", "start"]));

        daemon.WriteManifest(existing with { StrictOptIn = false });
        store.Save(new TerminalNodeConfig { StrictOptIn = true });
        Assert.Equal(1, await router.ExecuteAsync(["daemon", "start"]));
        await Assert.ThrowsAsync<DaemonPolicyMismatchException>(() => daemon.EnsureStartedAsync("hand", strictOptIn: true));
        daemon.WriteManifest(existing with { StrictOptIn = true });
        Assert.Equal(0, await router.ExecuteAsync(["daemon", "start", "--strict"]));
        Assert.True((await daemon.EnsureStartedAsync("hand"))!.StrictOptIn);
        Assert.Equal(0, await router.ExecuteAsync(["daemon", "status", "--json"]));
        Assert.Contains("\"strict_opt_in\": true", output.ToString());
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
