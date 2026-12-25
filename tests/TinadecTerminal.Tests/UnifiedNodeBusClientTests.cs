using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using TinadecTerminal.Bus;
using TinadecTerminal.Cli;
using TinadecTerminal.ExternalAgents;
using TinadecTerminal.Full;
using TinadecTerminal.Probe;
using TinadecTerminal.Security;
using TinadecTerminal.Tools;

namespace TinadecTerminal.Tests;

public sealed class UnifiedNodeBusClientTests : IDisposable
{
    private readonly string _workspaceRoot;

    public UnifiedNodeBusClientTests()
    {
        _workspaceRoot = Path.Combine(Path.GetTempPath(), $"tinadec_bus_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspaceRoot);
        File.WriteAllText(Path.Combine(_workspaceRoot, "README.md"), "# Demo Project");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_workspaceRoot)) Directory.Delete(_workspaceRoot, recursive: true); } catch { }
    }

    private sealed class InMemoryNodeBusTransport : INodeBusTransport
    {
        public bool IsConnected { get; private set; }
        public string? ConnectedUrl { get; private set; }
        public string? ConnectedToken { get; private set; }
        public List<WireEnvelope> SentFrames { get; } = [];
        public ConcurrentQueue<WireEnvelope> InboundFrames { get; } = new();

        public WireEnvelope? FrameOnConnect { get; set; }
        public bool FailSend { get; set; }

        public Task ConnectAsync(string wsUrl, string bearerToken, CancellationToken cancellationToken = default)
        {
            ConnectedUrl = wsUrl;
            ConnectedToken = bearerToken;
            IsConnected = true;
            if (FrameOnConnect is not null)
                InboundFrames.Enqueue(FrameOnConnect);
            return Task.CompletedTask;
        }

        public Task SendAsync(WireEnvelope envelope, CancellationToken cancellationToken = default)
        {
            SentFrames.Add(envelope);
            if (FailSend) throw new IOException("Transport closed during send.");
            return Task.CompletedTask;
        }

        public Task<WireEnvelope?> ReceiveAsync(CancellationToken cancellationToken = default)
        {
            if (InboundFrames.TryDequeue(out var next))
                return Task.FromResult<WireEnvelope?>(next);
            return Task.FromResult<WireEnvelope?>(null);
        }

        public Task CloseAsync(CancellationToken cancellationToken = default)
        {
            IsConnected = false;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsConnected = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeExternalAdapter(string id) : IExternalAgentAdapter
    {
        public string AgentId => id;
        public string AdapterKind => "cli_stdio";
        public string DisplayName => "Fake Claude Code";
        public IReadOnlyList<string> Capabilities => ["code_edit", "streaming"];

        public Task<ExternalAgentDescriptor> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ExternalAgentDescriptor
            {
                AgentId = AgentId,
                AdapterKind = AdapterKind,
                DisplayName = DisplayName,
                Version = "1.0.0-test",
                Capabilities = Capabilities,
                Available = true,
            });

        public async Task<ExternalAgentRunResult> ExecuteAsync(ExternalAgentRunRequest request, Func<string, ValueTask> onDelta, CancellationToken cancellationToken = default)
        {
            await onDelta("Part 1: ");
            await onDelta($"Handled '{request.Prompt}'");
            return new ExternalAgentRunResult { Ok = true, Summary = $"Part 1: Handled '{request.Prompt}'", SessionRef = "ext-sess-9" };
        }
    }

    private sealed class SilentRunner : ICommandRunner
    {
        public Task<CommandRunResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => Task.FromResult(new CommandRunResult(-1, "", "not found", NotFound: true));
    }

    [Fact]
    public async Task ConnectAndSync_EmitsNodeHelloAndContractCompliantManifestSync()
    {
        var transport = new InMemoryNodeBusTransport();
        var toolHost = SandboxedToolHost.CreateDefault(new SilentRunner());
        toolHost.RegisterWorkspace(new WorkspaceBoundary("proj_alpha", _workspaceRoot));

        var registry = new ExternalAgentRegistry();
        registry.Register(new FakeExternalAdapter("claude_code"));

        var client = new UnifiedNodeBusClient(
            new NodeBusOptions
            {
                NodeId = "node_1",
                NodeName = "build-box",
                NodeToken = "tok_secret_123",
                SpaceId = "chn_1",
                WsUrl = "wss://denv.example.com/ws/v1/office-bridge",
                Ring = "hand",
            },
            transport,
            new EnvironmentProber(new SilentRunner()),
            toolHost,
            registry);

        await client.ConnectAndSyncAsync();

        Assert.Equal("wss://denv.example.com/ws/v1/office-bridge?node_id=node_1", transport.ConnectedUrl);
        Assert.Equal("tok_secret_123", transport.ConnectedToken);
        Assert.Equal(2, transport.SentFrames.Count);
        Assert.Equal(BusFrameTypes.NodeHello, transport.SentFrames[0].Type);
        Assert.Equal(BusFrameTypes.NodeManifestSync, transport.SentFrames[1].Type);
        var hello = transport.SentFrames[0].Payload;
        Assert.False(hello.TryGetProperty("node_token", out _));
        Assert.False(hello.TryGetProperty("ring", out _));
        Assert.Equal("hand", hello.GetProperty("node_kind").GetString());
        Assert.Equal(4, hello.GetProperty("protocol_version").GetInt32());
        Assert.Equal("node_1", hello.GetProperty("node_id").GetString());

        // Verify raw JSON wire shape matches TinadecDenv protocol.NodeManifestSyncPayload
        var rawPayload = transport.SentFrames[1].Payload;
        Assert.Equal("node_1", rawPayload.GetProperty("node_id").GetString());
        Assert.Equal("chn_1", rawPayload.GetProperty("space_id").GetString());
        Assert.True(rawPayload.GetProperty("full").GetBoolean());
        Assert.Equal(JsonValueKind.False, rawPayload.GetProperty("provider_proxy").ValueKind);

        var toolsHandEl = rawPayload.GetProperty("tools_hand");
        Assert.Equal(JsonValueKind.Array, toolsHandEl.ValueKind);
        Assert.True(toolsHandEl.GetArrayLength() > 0);
        Assert.All(toolsHandEl.EnumerateArray(), item => Assert.Equal(JsonValueKind.String, item.ValueKind));

        var probeEl = rawPayload.GetProperty("probe");
        Assert.True(probeEl.TryGetProperty("os", out _));
        Assert.True(probeEl.TryGetProperty("arch", out _));
        Assert.True(probeEl.TryGetProperty("cpu_cores", out _));
        Assert.True(probeEl.TryGetProperty("memory_mb", out _));
        Assert.Equal(JsonValueKind.Array, probeEl.GetProperty("gpu_names").ValueKind);
        Assert.Equal(JsonValueKind.Array, probeEl.GetProperty("toolchains").ValueKind);
        Assert.True(probeEl.TryGetProperty("hostname", out _));

        var manifest = rawPayload.Deserialize(TerminalJsonContext.Default.NodeManifestSyncPayload)!;
        Assert.Equal("node_1", manifest.NodeId);
        Assert.True(manifest.Full);
        Assert.False(manifest.ProviderProxy);
        Assert.Equal("hand", manifest.Ring);
        Assert.Contains("file_read", manifest.ToolsHand);
        Assert.Contains("file_write", manifest.ToolsHand);
        Assert.Contains("shell_exec", manifest.ToolsHand);
        Assert.NotNull(manifest.Probe);
        Assert.Single(manifest.Workspaces);
        Assert.Equal("node_1", manifest.Workspaces[0].NodeId);
        Assert.Equal("proj_alpha", manifest.Workspaces[0].ProjectId);
        Assert.Equal("chn_1", manifest.Workspaces[0].SpaceId);
        Assert.Single(manifest.ExternalAgents);
        Assert.Equal("node_1", manifest.ExternalAgents[0].NodeId);
        Assert.Equal("claude_code", manifest.ExternalAgents[0].AgentId);
        Assert.Equal("cli_stdio", manifest.ExternalAgents[0].AdapterKind);
        Assert.Empty(manifest.Modes); // Layer 0 hand has no tinadec_mode engines

        // Verify companion summary wire field uses "name" (not "display_name")
        var compJson = JsonSerializer.SerializeToElement(
            new NodeCompanionManifestDto { CompanionId = "cmp_1", NodeId = "node_1", Name = "Xiaoya" },
            TerminalJsonContext.Default.NodeCompanionManifestDto);
        Assert.Equal("Xiaoya", compJson.GetProperty("name").GetString());
        Assert.False(compJson.TryGetProperty("display_name", out _));
    }

    [Theory]
    [InlineData("ws://127.0.0.1:8080/ws/v1/office-bridge", "ofn_abc", "ws://127.0.0.1:8080/ws/v1/office-bridge?node_id=ofn_abc")]
    [InlineData("wss://denv.example.com/ws/v1/office-bridge?foo=bar", "ofn_abc", "wss://denv.example.com/ws/v1/office-bridge?foo=bar&node_id=ofn_abc")]
    [InlineData("wss://denv.example.com/ws/v1/office-bridge?node_id=ofn_existing", "ofn_abc", "wss://denv.example.com/ws/v1/office-bridge?node_id=ofn_existing")]
    [InlineData("wss://denv.example.com/ws/v1/office-bridge?foo=1&node_id=ofn_existing", "ofn_abc", "wss://denv.example.com/ws/v1/office-bridge?foo=1&node_id=ofn_existing")]
    public async Task ConnectAndSync_AppendsNodeIdQueryWhenMissingWithoutDuplicating(string configuredWsUrl, string nodeId, string expectedWsUrl)
    {
        var transport = new InMemoryNodeBusTransport();
        var client = new UnifiedNodeBusClient(
            new NodeBusOptions
            {
                NodeId = nodeId,
                NodeName = "build-box",
                NodeToken = "tok_secret_123",
                WsUrl = configuredWsUrl,
                Ring = "hand",
            },
            transport,
            new EnvironmentProber(new SilentRunner()),
            SandboxedToolHost.CreateDefault(new SilentRunner()),
            new ExternalAgentRegistry());

        await client.ConnectAndSyncAsync();

        Assert.Equal(expectedWsUrl, transport.ConnectedUrl);
    }

    [Fact]
    public async Task ConnectAndSync_RejectsTokenInWsUrlQuery()
    {
        var transport = new InMemoryNodeBusTransport();
        var client = new UnifiedNodeBusClient(
            new NodeBusOptions
            {
                NodeId = "node_1",
                NodeName = "build-box",
                NodeToken = "tok_secret_123",
                WsUrl = "wss://denv.example.com/ws?token=leaked",
                Ring = "hand",
            },
            transport,
            new EnvironmentProber(new SilentRunner()),
            SandboxedToolHost.CreateDefault(new SilentRunner()),
            new ExternalAgentRegistry());

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.ConnectAndSyncAsync());
    }

    [Fact]
    public async Task ToolRemoteInvoke_ExecutesBoundedToolAndBlocksTraversalAndBadLease()
    {
        var transport = new InMemoryNodeBusTransport();
        var toolHost = SandboxedToolHost.CreateDefault(new SilentRunner());
        toolHost.RegisterWorkspace(new WorkspaceBoundary("proj_alpha", _workspaceRoot));

        var client = new UnifiedNodeBusClient(
            new NodeBusOptions
            {
                NodeId = "node_1",
                NodeName = "build-box",
                NodeToken = "tok_secret_123",
                WsUrl = "wss://denv.example.com/ws",
                Ring = "hand",
                ExpectedLeaseSecret = "lease_valid_999",
            },
            transport,
            new EnvironmentProber(new SilentRunner()),
            toolHost,
            new ExternalAgentRegistry());

        await client.ConnectAndSyncAsync();
        transport.SentFrames.Clear();

        // 1. Valid invoke
        var goodPayload = JsonSerializer.SerializeToElement(new ToolRemoteInvokePayload
        {
            CallId = "call_1",
            LeaseToken = "lease_valid_999",
            TargetWorkspaceId = "proj_alpha",
            ToolId = "file_read",
            CallerRole = "owner",
            Args = JsonDocument.Parse("""{"path":"README.md"}""").RootElement.Clone(),
        }, TerminalJsonContext.Default.ToolRemoteInvokePayload);

        await client.HandleInboundFrameAsync(new WireEnvelope { Type = BusFrameTypes.ToolRemoteInvoke, Payload = goodPayload });
        var goodRes = transport.SentFrames.Last().Payload.Deserialize(TerminalJsonContext.Default.ToolRemoteResultPayload)!;
        Assert.True(goodRes.Ok);
        Assert.Contains("# Demo Project", goodRes.Preview);

        // 2. Traversal attack blocked
        var badPathPayload = JsonSerializer.SerializeToElement(new ToolRemoteInvokePayload
        {
            CallId = "call_2",
            LeaseToken = "lease_valid_999",
            TargetWorkspaceId = "proj_alpha",
            ToolId = "file_read",
            CallerRole = "owner",
            Args = JsonDocument.Parse("""{"path":"../../etc/passwd"}""").RootElement.Clone(),
        }, TerminalJsonContext.Default.ToolRemoteInvokePayload);

        await client.HandleInboundFrameAsync(new WireEnvelope { Type = BusFrameTypes.ToolRemoteInvoke, Payload = badPathPayload });
        var badPathRes = transport.SentFrames.Last().Payload.Deserialize(TerminalJsonContext.Default.ToolRemoteResultPayload)!;
        Assert.False(badPathRes.Ok);
        Assert.Equal("workspace_boundary_violation", badPathRes.ErrorCode);

        // 3. Invalid lease token blocked
        var badLeasePayload = JsonSerializer.SerializeToElement(new ToolRemoteInvokePayload
        {
            CallId = "call_3",
            LeaseToken = "wrong_lease",
            TargetWorkspaceId = "proj_alpha",
            ToolId = "file_read",
            CallerRole = "owner",
            Args = JsonDocument.Parse("""{"path":"README.md"}""").RootElement.Clone(),
        }, TerminalJsonContext.Default.ToolRemoteInvokePayload);

        await client.HandleInboundFrameAsync(new WireEnvelope { Type = BusFrameTypes.ToolRemoteInvoke, Payload = badLeasePayload });
        var badLeaseRes = transport.SentFrames.Last().Payload.Deserialize(TerminalJsonContext.Default.ToolRemoteResultPayload)!;
        Assert.False(badLeaseRes.Ok);
        Assert.Equal("invalid_lease_token", badLeaseRes.ErrorCode);
    }

    [Theory]
    [InlineData(null, "guest_forbidden")]
    [InlineData("guest", "guest_forbidden")]
    [InlineData("member", "policy_denied")]
    public async Task ToolRemoteInvoke_LeaseDoesNotGrantOwnerPrivileges(string? role, string expectedCode)
    {
        var transport = new InMemoryNodeBusTransport();
        var client = CreateHandClient(transport, new FakeExternalAdapter("unused"));
        var payload = JsonElement.Parse($$"""
            {"call_id":"read","lease_token":"lease","target_workspace_id":"proj_alpha","tool_id":"file_read",
             {{(role is null ? "" : $"\"caller_role\":\"{role}\",")}}"args":{"path":"README.md"} }
            """);
        await client.HandleInboundFrameAsync(new WireEnvelope { Type = BusFrameTypes.ToolRemoteInvoke, Payload = payload });

        var result = Assert.Single(transport.SentFrames).Payload;
        Assert.False(result.GetProperty("ok").GetBoolean());
        Assert.Equal(expectedCode, result.GetProperty("error_code").GetString());
        Assert.Equal(string.Empty, result.GetProperty("preview").GetString());
    }

    [Fact]
    public async Task HandRing_DoesNotExposeOrExecuteLocalCoreModes()
    {
        var transport = new InMemoryNodeBusTransport();
        var engine = new HeadlessCoreEngine(SandboxedToolHost.CreateDefault(), options: new HeadlessCoreOptions { DisableCoreDiscovery = true });
        var client = CreateHandClient(transport, new FakeExternalAdapter("unused"), engine);
        await client.ConnectAndSyncAsync();
        var manifest = Assert.Single(transport.SentFrames, f => f.Type == BusFrameTypes.NodeManifestSync);
        Assert.Empty(manifest.Payload.GetProperty("modes").EnumerateArray());
        await client.HandleInboundFrameAsync(new WireEnvelope
        {
            Type = BusFrameTypes.SessionDispatch,
            Payload = JsonElement.Parse("""{"dispatch_id":"d","thread_id":"t","project_id":"proj_alpha","executor_kind":"tinadec_mode","mode_slug":"review","caller_role":"owner","text":"Inspect"}"""),
        });
        var error = Assert.Single(transport.SentFrames, f => f.Type == BusFrameTypes.SessionError);
        Assert.Equal("full_profile_required", error.Payload.GetProperty("code").GetString());
    }

    [Fact]
    public async Task SessionDispatch_RoutesExternalCliAndFullModeAndP2pAndGates()
    {
        var transport = new InMemoryNodeBusTransport();
        var toolHost = SandboxedToolHost.CreateDefault(new SilentRunner());
        toolHost.RegisterWorkspace(new WorkspaceBoundary("proj_alpha", _workspaceRoot));

        var registry = new ExternalAgentRegistry();
        registry.Register(new FakeExternalAdapter("claude_code"));
        var stubCoreHttp = new HttpClient(new StubCoreHttpHandler());
        var engine = new HeadlessCoreEngine(
            toolHost,
            options: new HeadlessCoreOptions { CoreUrlOverride = "http://127.0.0.1:49991" },
            httpClient: stubCoreHttp,
            envReader: _ => null);

        var client = new UnifiedNodeBusClient(
            new NodeBusOptions
            {
                NodeId = "node_brain",
                NodeName = "dev-box",
                NodeToken = "tok_secret_123",
                WsUrl = "wss://denv.example.com/ws",
                Ring = "brain",
                ProviderProxyEnabled = true,
            },
            transport,
            new EnvironmentProber(new SilentRunner()),
            toolHost,
            registry,
            engine);

        await client.ConnectAndSyncAsync();
        var brainManifestFrame = Assert.Single(transport.SentFrames, f => f.Type == BusFrameTypes.NodeManifestSync);
        Assert.Equal(JsonValueKind.True, brainManifestFrame.Payload.GetProperty("provider_proxy").ValueKind);
        var brainManifest = brainManifestFrame.Payload.Deserialize(TerminalJsonContext.Default.NodeManifestSyncPayload)!;
        Assert.True(brainManifest.ProviderProxy);
        Assert.NotEmpty(brainManifest.Modes);
        Assert.All(brainManifest.Modes, m => Assert.Equal("node_brain", m.NodeId));
        transport.SentFrames.Clear();

        // 1. External CLI dispatch streams deltas & completes
        var extDispatch = JsonSerializer.SerializeToElement(new SessionDispatchPayload
        {
            DispatchId = "disp_ext_1",
            ThreadId = "th_1",
            ProjectId = "proj_alpha",
            ExecutorKind = "external_cli",
            ExternalAgentId = "claude_code",
            Text = "Check build",
        }, TerminalJsonContext.Default.SessionDispatchPayload);

        await client.HandleInboundFrameAsync(new WireEnvelope { Type = BusFrameTypes.SessionDispatch, Payload = extDispatch });
        Assert.Equal(2, transport.SentFrames.Count(f => f.Type == BusFrameTypes.SessionDelta));
        var complete = transport.SentFrames.Single(f => f.Type == BusFrameTypes.SessionComplete)
            .Payload.Deserialize(TerminalJsonContext.Default.SessionCompletePayload)!;
        Assert.Equal("Part 1: Handled 'Check build'", complete.Summary);

        transport.SentFrames.Clear();

        // 2. tinadec_mode dispatch runs HeadlessCoreEngine
        var modeDispatch = JsonSerializer.SerializeToElement(new SessionDispatchPayload
        {
            DispatchId = "disp_mode_1",
            ThreadId = "th_2",
            ProjectId = "proj_alpha",
            ExecutorKind = "tinadec_mode",
            ModeVersionId = "mode:plan:v1",
            Text = "Draft refactor plan",
        }, TerminalJsonContext.Default.SessionDispatchPayload);

        await client.HandleInboundFrameAsync(new WireEnvelope { Type = BusFrameTypes.SessionDispatch, Payload = modeDispatch });
        Assert.Contains(transport.SentFrames, f => f.Type == BusFrameTypes.SessionDelta);
        Assert.Contains(transport.SentFrames, f => f.Type == BusFrameTypes.SessionComplete);

        // 3. session.archive tracking
        var archivePayload = JsonSerializer.SerializeToElement(new SessionArchivePayload
        {
            ThreadId = "th_2",
            Archived = true,
        }, TerminalJsonContext.Default.SessionArchivePayload);
        await client.HandleInboundFrameAsync(new WireEnvelope { Type = BusFrameTypes.SessionArchive, Payload = archivePayload });
        Assert.True(client.IsThreadArchived("th_2"));

        // 4. P2P offer -> answer + ice
        transport.SentFrames.Clear();
        var offer = JsonSerializer.SerializeToElement(new P2pSignalPayload
        {
            SessionId = "p2p_1",
            TargetNodeId = "node_peer",
            TransportHint = "lan",
            Ticket = "short_lived_ticket_abc",
            SdpOrEndpoint = "mtls://192.168.1.50:9443",
        }, TerminalJsonContext.Default.P2pSignalPayload);
        await client.HandleInboundFrameAsync(new WireEnvelope { Type = BusFrameTypes.P2pOffer, Payload = offer });

        var answerFrame = Assert.Single(transport.SentFrames, f => f.Type == BusFrameTypes.P2pAnswer);
        var answer = answerFrame.Payload.Deserialize(TerminalJsonContext.Default.P2pSignalPayload)!;
        Assert.Equal("lan", answer.TransportHint);
        Assert.Equal("p2p_1", answer.SessionId);

        var ice = JsonSerializer.SerializeToElement(new P2pSignalPayload
        {
            SessionId = "p2p_1",
            TargetNodeId = "node_peer",
            TransportHint = "ice",
            Ticket = "short_lived_ticket_abc",
            SdpOrEndpoint = "candidate:1 1 UDP 2122260223 192.168.1.50 51234 typ host",
        }, TerminalJsonContext.Default.P2pSignalPayload);
        await client.HandleInboundFrameAsync(new WireEnvelope { Type = BusFrameTypes.P2pIce, Payload = ice });
        Assert.Single(client.P2p.ActiveSessions.Single(s => s.SessionId == "p2p_1").IceCandidates);

        // 5. Anti-TOCTOU Gate request -> wrong nonce rejected -> valid nonce approved -> idempotent replay
        transport.SentFrames.Clear();
        var gateTask = client.RequestGateAsync(
            "gate_1",
            "disp_mode_1",
            "diff_approval",
            "Apply patch",
            "Modify 2 files",
            JsonDocument.Parse("""{"files":2}""").RootElement.Clone());

        var gateReqFrame = Assert.Single(transport.SentFrames, f => f.Type == BusFrameTypes.InteractionGateRequested);
        var gateReq = gateReqFrame.Payload.Deserialize(TerminalJsonContext.Default.InteractionGateRequestedPayload)!;

        // Wrong nonce rejected
        var badNonce = JsonSerializer.SerializeToElement(new InteractionGateDecidedPayload
        {
            GateId = "gate_1",
            Nonce = "wrong_nonce",
            Decision = "approved",
            IdempotencyKey = "idem_1",
        }, TerminalJsonContext.Default.InteractionGateDecidedPayload);
        await client.HandleInboundFrameAsync(new WireEnvelope { Type = BusFrameTypes.InteractionGateDecided, Payload = badNonce });
        var badGateRes = transport.SentFrames.Last().Payload.Deserialize(TerminalJsonContext.Default.InteractionGateResultPayload)!;
        Assert.False(badGateRes.Ok);
        Assert.Equal("gate_nonce_mismatch", badGateRes.ErrorCode);

        // Valid nonce succeeds
        var goodDecision = JsonSerializer.SerializeToElement(new InteractionGateDecidedPayload
        {
            GateId = "gate_1",
            Nonce = gateReq.Nonce,
            Decision = "approved",
            IdempotencyKey = "idem_2",
        }, TerminalJsonContext.Default.InteractionGateDecidedPayload);
        await client.HandleInboundFrameAsync(new WireEnvelope { Type = BusFrameTypes.InteractionGateDecided, Payload = goodDecision });
        var decided = await gateTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("approved", decided.Decision);

        // Replay of same idempotency key succeeds idempotently
        await client.HandleInboundFrameAsync(new WireEnvelope { Type = BusFrameTypes.InteractionGateDecided, Payload = goodDecision });
        var replayRes = transport.SentFrames.Last().Payload.Deserialize(TerminalJsonContext.Default.InteractionGateResultPayload)!;
        Assert.True(replayRes.Ok);
    }

    [Fact]
    public async Task GateSendFailure_DoesNotLeaveAnApprovableGate()
    {
        var transport = new InMemoryNodeBusTransport { FailSend = true };
        var client = CreateHandClient(transport, new FakeExternalAdapter("unused"));
        await Assert.ThrowsAsync<IOException>(() => client.RequestGateAsync(
            "gate", "dispatch", "tool_approval", "Edit", "Summary", default));
        transport.FailSend = false;
        await client.HandleInboundFrameAsync(Approve(Assert.Single(transport.SentFrames), "late"));
        Assert.Equal("gate_not_found", transport.SentFrames.Last().Payload.GetProperty("error_code").GetString());
    }

    [Fact]
    public async Task GateTimeout_DropsPendingRequestWithoutWaitingForADecision()
    {
        var transport = new InMemoryNodeBusTransport();
        var client = CreateHandClient(transport, new FakeExternalAdapter("unused"));
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<TimeoutException>(() => client.RequestGateAsync(
            "gate", "dispatch", "tool_approval", "Edit", "Summary", default, TimeSpan.FromMilliseconds(10), wait.Token));
        var gate = Assert.Single(transport.SentFrames);
        await client.HandleInboundFrameAsync(Approve(gate, "late"), wait.Token);
        Assert.Equal("gate_not_found", transport.SentFrames.Last().Payload.GetProperty("error_code").GetString());
    }

    [Fact]
    public async Task GateReplay_IsScopedToGateNonceAndDecision()
    {
        var transport = new InMemoryNodeBusTransport();
        var client = CreateHandClient(transport, new FakeExternalAdapter("unused"));
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        foreach (var gateId in new[] { "first", "second" })
        {
            var waiting = client.RequestGateAsync(gateId, "dispatch", "tool_approval", "Edit", "Summary", default, cancellationToken: wait.Token);
            var approval = Approve(transport.SentFrames.Last(), "same_key");
            await client.HandleInboundFrameAsync(approval, wait.Token);
            Assert.Equal(gateId, (await waiting).GateId);
            var original = approval.Payload.Deserialize(TerminalJsonContext.Default.InteractionGateDecidedPayload)!;
            foreach (var changed in new[] { original with { Nonce = "different" }, original with { Decision = "rejected" } })
            {
                await client.HandleInboundFrameAsync(approval with
                {
                    Payload = JsonSerializer.SerializeToElement(changed, TerminalJsonContext.Default.InteractionGateDecidedPayload),
                }, wait.Token);
                Assert.False(transport.SentFrames.Last().Payload.GetProperty("ok").GetBoolean());
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionCancel_ImmediatelyOrAtGate_EndsOnlyTheCancelledDispatch(bool waitForGate)
    {
        var transport = new BlockingChannelTransport();
        var adapter = new GatedLongRunningAdapter(new(TaskCreationOptions.RunContinuationsAsynchronously));
        var client = CreateHandClient(transport, adapter);
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.HandleInboundFrameAsync(new WireEnvelope
        {
            Type = BusFrameTypes.SessionDispatch,
            Id = "envelope_id",
            Payload = JsonElement.Parse("""{"dispatch_id":"d","thread_id":"t","project_id":"proj_alpha","executor_kind":"external_cli","external_agent_id":"gated_agent","caller_role":"member","permission_mode":"auto_approve","text":"Edit"}"""),
        }, wait.Token, dispatchConcurrently: true);
        var gate = waitForGate ? await transport.WaitForSentFrameAsync(BusFrameTypes.InteractionGateRequested, wait.Token) : null;
        Assert.Equal(1, client.ActiveDispatchCount);
        await client.HandleInboundFrameAsync(new WireEnvelope
        {
            Type = BusFrameTypes.SessionCancel,
            Payload = JsonElement.Parse("""{"dispatch_id":"d","thread_id":"t","office_session_id":""}"""),
        }, wait.Token);
        await client.WaitForActiveDispatchesAsync(wait.Token);

        Assert.Equal(0, client.ActiveDispatchCount);
        var terminal = Assert.Single(transport.SentFrames, f => f.Type is BusFrameTypes.SessionComplete or BusFrameTypes.SessionError);
        Assert.Equal(BusFrameTypes.SessionError, terminal.Type);
        Assert.Equal("cancelled", terminal.Payload.GetProperty("code").GetString());
        if (gate is not null)
        {
            await client.HandleInboundFrameAsync(Approve(gate, "late"), wait.Token);
            var result = Assert.Single(transport.SentFrames, f => f.Type == BusFrameTypes.InteractionGateResult);
            Assert.False(result.Payload.GetProperty("ok").GetBoolean());
            Assert.Equal("gate_not_found", result.Payload.GetProperty("error_code").GetString());
        }
    }

    [Fact]
    public async Task RunReceiveLoop_ProcessesSteeringAndGateDecisionsDuringDispatch()
    {
        var transport = new BlockingChannelTransport();
        var toolHost = SandboxedToolHost.CreateDefault(new SilentRunner());
        toolHost.RegisterWorkspace(new WorkspaceBoundary("proj_alpha", _workspaceRoot));

        var bindingsPath = Path.Combine(_workspaceRoot, "bindings.json");
        var bindings = new SessionBindingStore(bindingsPath);
        var gateResolved = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var registry = new ExternalAgentRegistry();
        registry.Register(new GatedLongRunningAdapter(gateResolved));

        var client = new UnifiedNodeBusClient(
            new NodeBusOptions
            {
                NodeId = "node_hand_1",
                NodeName = "build-box",
                NodeToken = "tok_secret_123",
                WsUrl = "wss://denv.example.com/ws",
                Ring = "hand",
                PresetPolicy = AccessPresetPolicy.FromKind(AccessPresetKind.TeamShared, strictOptIn: true),
            },
            transport,
            new EnvironmentProber(new SilentRunner()),
            toolHost,
            registry,
            bindingStore: bindings);

        await client.ConnectAndSyncAsync();
        transport.SentFrames.Clear();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var loopTask = client.RunReceiveLoopAsync(cts.Token);

        // 1. Dispatch a gated external_cli task
        var dispatchPayload = JsonSerializer.SerializeToElement(new SessionDispatchPayload
        {
            DispatchId = "disp_concurrent_1",
            ThreadId = "th_concurrent_1",
            ProjectId = "proj_alpha",
            ExecutorKind = "external_cli",
            ExternalAgentId = "gated_agent",
            PermissionMode = "ask",
            Text = "Apply change",
        }, TerminalJsonContext.Default.SessionDispatchPayload);
        transport.EnqueueInbound(new WireEnvelope { Type = BusFrameTypes.SessionDispatch, Payload = dispatchPayload });

        // Wait until the background dispatch emits interaction.gate_requested
        var gateReqFrame = await transport.WaitForSentFrameAsync(BusFrameTypes.InteractionGateRequested, cts.Token);
        var gateReq = gateReqFrame.Payload.Deserialize(TerminalJsonContext.Default.InteractionGateRequestedPayload)!;

        // 2. While dispatch is blocked awaiting gate, send session.steer & interaction.gate_decided on the SAME receive loop!
        var steerPayload = JsonSerializer.SerializeToElement(new SessionSteerPayload
        {
            DispatchId = "disp_concurrent_1",
            ThreadId = "th_concurrent_1",
            Guidance = "Focus on unit tests",
        }, TerminalJsonContext.Default.SessionSteerPayload);
        transport.EnqueueInbound(new WireEnvelope { Type = BusFrameTypes.SessionSteer, Payload = steerPayload });

        var decisionPayload = JsonSerializer.SerializeToElement(new InteractionGateDecidedPayload
        {
            GateId = gateReq.GateId,
            Nonce = gateReq.Nonce,
            Decision = "approved",
            IdempotencyKey = "idem_concurrent_1",
        }, TerminalJsonContext.Default.InteractionGateDecidedPayload);
        transport.EnqueueInbound(new WireEnvelope { Type = BusFrameTypes.InteractionGateDecided, Payload = decisionPayload });

        // 3. Verify dispatch unblocked and completed cleanly (proving zero deadlock!)
        var completeFrame = await transport.WaitForSentFrameAsync(BusFrameTypes.SessionComplete, cts.Token);
        var complete = completeFrame.Payload.Deserialize(TerminalJsonContext.Default.SessionCompletePayload)!;
        Assert.Equal("real_ext_sess_777", complete.SessionRef);
        await client.WaitForActiveDispatchesAsync(cts.Token);
        Assert.True(await gateResolved.Task.WaitAsync(cts.Token));
        Assert.Empty(client.GetPendingSteeringGuidance("disp_concurrent_1"));

        // 4. Verify persistent bindings.json recorded the external session_ref across restarts
        var reloadedBindings = new SessionBindingStore(bindingsPath);
        var saved = reloadedBindings.TryGet("th_concurrent_1");
        Assert.NotNull(saved);
        Assert.Equal("real_ext_sess_777", saved!.ExternalSessionRef);

        transport.CompleteInbound();
        await loopTask;
    }

    [Fact]
    public async Task RealDenvSessionDispatch_WithoutCallerRole_RunsAndPublishesSessionRef()
    {
        var transport = new InMemoryNodeBusTransport();
        var client = CreateHandClient(transport, new EventingAdapter("claude_code"));

        var raw = """
            {
              "dispatch_id": "wdisp_abc123",
              "binding_key": "node_1:proj_alpha:wth_1",
              "thread_id": "wth_1",
              "conversation_id": "cnv_dev",
              "project_id": "proj_alpha",
              "executor_kind": "external_cli",
              "external_agent_id": "claude_code",
              "permission_mode": "auto_approve",
              "text": "Fix the lock",
              "attachments": [
                {"attachment_id": "att_1", "name": "notes.txt", "mime_type": "text/plain", "uri": "blob://att_1", "size_bytes": 12}
              ]
            }
            """;
        await client.HandleInboundFrameAsync(new WireEnvelope
        {
            Type = BusFrameTypes.SessionDispatch,
            Id = "wdisp_abc123",
            Payload = JsonDocument.Parse(raw).RootElement.Clone(),
        });

        Assert.DoesNotContain(transport.SentFrames, f => f.Type == BusFrameTypes.SessionError);
        var complete = transport.SentFrames.Single(f => f.Type == BusFrameTypes.SessionComplete).Payload;
        Assert.Equal("wdisp_abc123", complete.GetProperty("dispatch_id").GetString());
        Assert.Equal("wth_1", complete.GetProperty("thread_id").GetString());
        Assert.Equal("ext-sess-9", complete.GetProperty("office_session_id").GetString());
        Assert.Equal("ext-sess-9", complete.GetProperty("session_ref").GetString());
        Assert.NotEqual("wdisp_abc123", complete.GetProperty("office_session_id").GetString());
        var artifact = Assert.Single(complete.GetProperty("artifacts").EnumerateArray());
        Assert.Equal("wdisp_abc123", artifact.GetProperty("dispatch_id").GetString());
        Assert.Equal("file", artifact.GetProperty("kind").GetString());
        Assert.Equal("wth_1", artifact.GetProperty("thread_id").GetString());

        var delta = transport.SentFrames.First(f => f.Type == BusFrameTypes.SessionDelta).Payload;
        Assert.Equal(string.Empty, delta.GetProperty("office_session_id").GetString());
        Assert.True(delta.TryGetProperty("run_id", out _));
        Assert.True(delta.GetProperty("seq").GetInt64() > 0);

        var progress = transport.SentFrames.Single(f => f.Type == BusFrameTypes.SessionProgress).Payload;
        Assert.Equal("plan_updated", progress.GetProperty("kind").GetString());
        Assert.Equal(JsonValueKind.Object, progress.GetProperty("payload").ValueKind);
    }

    [Fact]
    public async Task LegacyDispatchWithoutCallerRole_GatesWritesAsTrustedMember()
    {
        var transport = new BlockingChannelTransport();
        var registryGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = CreateHandClient(transport, new GatedLongRunningAdapter(registryGate));
        var dispatch = JsonDocument.Parse("""{"dispatch_id":"wdisp_legacy","thread_id":"wth_legacy","project_id":"proj_alpha","executor_kind":"external_cli","external_agent_id":"gated_agent","permission_mode":"auto_approve","text":"Apply the patch"}""").RootElement.Clone();

        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var running = client.HandleInboundFrameAsync(new WireEnvelope
        {
            Type = BusFrameTypes.SessionDispatch, Payload = dispatch,
        }, wait.Token);
        var gate = await transport.WaitForSentFrameAsync(BusFrameTypes.InteractionGateRequested, wait.Token);
        Assert.Equal("diff_approval", gate.Payload.GetProperty("gate_kind").GetString());

        await client.HandleInboundFrameAsync(Approve(gate, "idem_legacy"), wait.Token);
        await running.WaitAsync(wait.Token);
        Assert.True(await registryGate.Task.WaitAsync(wait.Token));
        Assert.Single(transport.SentFrames, f => f.Type == BusFrameTypes.SessionComplete);
    }

    [Fact]
    public async Task RealDenvOptInStrictDispatch_RequestsGateInsteadOfAutoApproving()
    {
        var transport = new BlockingChannelTransport();
        var client = CreateHandClient(transport, new GatedLongRunningAdapter(new(TaskCreationOptions.RunContinuationsAsynchronously)));
        var raw = """
            {
              "dispatch_id": "wdisp_strict",
              "thread_id": "wth_strict",
              "conversation_id": "cnv_dev",
              "project_id": "proj_alpha",
              "executor_kind": "external_cli",
              "external_agent_id": "gated_agent",
              "caller_role": "owner",
              "permission_mode": "opt_in_strict",
              "text": "Apply the patch"
            }
            """;
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var running = client.HandleInboundFrameAsync(new WireEnvelope
        {
            Type = BusFrameTypes.SessionDispatch,
            Payload = JsonElement.Parse(raw),
        }, wait.Token);
        var gateFrame = await transport.WaitForSentFrameAsync(BusFrameTypes.InteractionGateRequested, wait.Token);
        Assert.Equal("wth_strict", gateFrame.Payload.GetProperty("thread_id").GetString());
        Assert.Equal("cnv_dev", gateFrame.Payload.GetProperty("conversation_id").GetString());
        Assert.Equal(JsonValueKind.Object, gateFrame.Payload.GetProperty("payload").ValueKind);

        await client.HandleInboundFrameAsync(Approve(gateFrame, "idem_strict"), wait.Token);
        await running.WaitAsync(wait.Token);

        var result = Assert.Single(transport.SentFrames, f => f.Type == BusFrameTypes.InteractionGateResult).Payload;
        Assert.True(result.GetProperty("ok").GetBoolean());
        Assert.False(result.TryGetProperty("error_message", out _));
        Assert.False(result.TryGetProperty("decision", out _));
        Assert.Single(transport.SentFrames, f => f.Type == BusFrameTypes.SessionComplete);
    }

    [Fact]
    public async Task OwnerWithoutStrictOptIn_CanApproveAStandardWriteDirectly()
    {
        var transport = new BlockingChannelTransport();
        var client = CreateHandClient(transport, new GatedLongRunningAdapter(new(TaskCreationOptions.RunContinuationsAsynchronously)));
        using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await client.HandleInboundFrameAsync(new WireEnvelope
        {
            Type = BusFrameTypes.SessionDispatch,
            Payload = JsonElement.Parse("""{"dispatch_id":"d","thread_id":"t","project_id":"proj_alpha","executor_kind":"external_cli","external_agent_id":"gated_agent","caller_role":"owner","permission_mode":"auto_approve","text":"Edit"}"""),
        }, wait.Token);
        Assert.DoesNotContain(transport.SentFrames, f => f.Type == BusFrameTypes.InteractionGateRequested);
        Assert.Single(transport.SentFrames, f => f.Type == BusFrameTypes.SessionComplete);
    }

    [Theory]
    [InlineData("guest")]
    [InlineData("unknown")]
    [InlineData(" ")]
    public async Task ExplicitGuestOrUnknownCallerRole_IsRejected(string role)
    {
        var transport = new InMemoryNodeBusTransport();
        var client = CreateHandClient(transport, new FakeExternalAdapter("claude_code"));
        var raw = $$"""
            {
              "dispatch_id": "wdisp_guest",
              "thread_id": "wth_guest",
              "project_id": "proj_alpha",
              "executor_kind": "external_cli",
              "external_agent_id": "claude_code",
              "permission_mode": "auto_approve",
              "caller_role": "{{role}}",
              "text": "nope"
            }
            """;
        await client.HandleInboundFrameAsync(new WireEnvelope
        {
            Type = BusFrameTypes.SessionDispatch,
            Payload = JsonDocument.Parse(raw).RootElement.Clone(),
        });

        var error = transport.SentFrames.Single(f => f.Type == BusFrameTypes.SessionError).Payload;
        Assert.Equal("guest_forbidden", error.GetProperty("code").GetString());
        Assert.Equal(string.Empty, error.GetProperty("office_session_id").GetString());
    }

    [Fact]
    public void NormalizeOfficeWebSocketUrl_ResolvesRelativeAndUpgradesMatchingHttps()
    {
        Assert.Equal(
            "ws://127.0.0.1:8090/ws/v1/office-bridge",
            UnifiedNodeBusClient.NormalizeOfficeWebSocketUrl("http://127.0.0.1:8090", "/ws/v1/office-bridge"));
        Assert.Equal(
            "wss://denv.example.com/ws/v1/office-bridge",
            UnifiedNodeBusClient.NormalizeOfficeWebSocketUrl("https://denv.example.com", "ws://denv.example.com/ws/v1/office-bridge"));
        Assert.Equal(
            "ws://127.0.0.1:8090/ws/v1/office-bridge",
            UnifiedNodeBusClient.NormalizeOfficeWebSocketUrl("http://127.0.0.1:8090", "ws://127.0.0.1:8090/ws/v1/office-bridge"));
        Assert.Equal(
            "wss://other.example.com/ws/v1/office-bridge",
            UnifiedNodeBusClient.NormalizeOfficeWebSocketUrl("https://denv.example.com", "wss://other.example.com/ws/v1/office-bridge"));
    }

    [Fact]
    public async Task WelcomeHeartbeatAndRevoke_UpdateIntervalAndStopReconnect()
    {
        var transport = new InMemoryNodeBusTransport();
        var client = CreateHandClient(transport, new FakeExternalAdapter("claude_code"));
        await client.HandleInboundFrameAsync(new WireEnvelope
        {
            Type = BusFrameTypes.NodeWelcome,
            Payload = JsonDocument.Parse("""{"node_id":"node_1","space_id":"chn_1","paused":false,"heartbeat_interval_ms":15000}""").RootElement.Clone(),
        });
        Assert.Equal(15_000, client.HeartbeatIntervalMs);

        await client.HandleInboundFrameAsync(new WireEnvelope
        {
            Type = BusFrameTypes.NodeWelcome,
            Payload = JsonDocument.Parse("""{"heartbeat_interval_ms":90000}""").RootElement.Clone(),
        });
        Assert.Equal(20_000, client.HeartbeatIntervalMs);

        var connects = 0;
        string? status = null;
        var reconnecting = new UnifiedNodeBusClient(
            new NodeBusOptions
            {
                NodeId = "node_1",
                NodeName = "build-box",
                NodeToken = "tok_secret_123",
                WsUrl = "wss://denv.example.com/ws/v1/office-bridge",
                Ring = "hand",
            },
            new InMemoryNodeBusTransport(),
            new EnvironmentProber(new SilentRunner()),
            SandboxedToolHost.CreateDefault(new SilentRunner()),
            new ExternalAgentRegistry());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await reconnecting.RunWithReconnectAsync(() =>
        {
            connects++;
            var next = new InMemoryNodeBusTransport
            {
                FrameOnConnect = new WireEnvelope
                {
                    Type = BusFrameTypes.NodeRevoked,
                    Payload = JsonDocument.Parse("""{"reason":"revoked_by_admin"}""").RootElement.Clone(),
                },
            };
            return next;
        }, message => status = message, cts.Token);

        Assert.Equal(1, connects);
        Assert.Contains("revoked", (status ?? string.Empty).ToLowerInvariant());
    }

    private UnifiedNodeBusClient CreateHandClient(INodeBusTransport transport, IExternalAgentAdapter adapter, ILocalModeDispatcher? engine = null)
    {
        var toolHost = SandboxedToolHost.CreateDefault(new SilentRunner());
        toolHost.RegisterWorkspace(new WorkspaceBoundary("proj_alpha", _workspaceRoot));
        var registry = new ExternalAgentRegistry();
        registry.Register(adapter);
        return new UnifiedNodeBusClient(
            new NodeBusOptions
            {
                NodeId = "node_1",
                NodeName = "build-box",
                NodeToken = "tok_secret_123",
                SpaceId = "chn_1",
                WsUrl = "wss://denv.example.com/ws/v1/office-bridge",
                Ring = "hand",
            },
            transport,
            new EnvironmentProber(new SilentRunner()),
            toolHost,
            registry,
            engine);
    }

    private static WireEnvelope Approve(WireEnvelope gate, string key) => new()
    {
        Type = BusFrameTypes.InteractionGateDecided,
        Payload = JsonSerializer.SerializeToElement(new InteractionGateDecidedPayload
        {
            GateId = gate.Payload.GetProperty("gate_id").GetString()!,
            Nonce = gate.Payload.GetProperty("nonce").GetString()!,
            Decision = "approved",
            IdempotencyKey = key,
        }, TerminalJsonContext.Default.InteractionGateDecidedPayload),
    };

    private sealed class EventingAdapter(string id) : IExternalAgentAdapter
    {
        public string AgentId => id;
        public string AdapterKind => "cli_stdio";
        public string DisplayName => "Eventing CLI";
        public IReadOnlyList<string> Capabilities => ["streaming"];

        public Task<ExternalAgentDescriptor> ProbeAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(new ExternalAgentDescriptor
            {
                AgentId = AgentId,
                AdapterKind = AdapterKind,
                DisplayName = DisplayName,
                Available = true,
            });

        public async Task<ExternalAgentRunResult> ExecuteAsync(ExternalAgentRunRequest request, Func<string, ValueTask> onDelta, CancellationToken cancellationToken = default)
        {
            await onDelta("delta");
            if (request.OnEvent is not null)
            {
                await request.OnEvent(new ExternalAgentEvent
                {
                    Kind = ExternalAgentEventKinds.Progress,
                    Payload = JsonDocument.Parse("\"not-an-object\"").RootElement.Clone(),
                });
                await request.OnEvent(new ExternalAgentEvent
                {
                    Kind = ExternalAgentEventKinds.Artifact,
                    ArtifactKind = "patch",
                    ArtifactUri = "notes.txt",
                    Title = "notes",
                });
            }

            return new ExternalAgentRunResult { Ok = true, Summary = "done", SessionRef = "ext-sess-9" };
        }
    }

    private sealed class StubCoreHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/api/v1/health")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"status":"ok"}""", Encoding.UTF8, "application/json") });
            if (path == "/api/v1/agent-modes")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""[{"slug":"plan","latest_published_mode_version_id":"1f77351d-273e-4038-92c3-0313b019c15d"}]""", Encoding.UTF8, "application/json") });
            if (path == "/api/v1/projects")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"11111111-1111-1111-1111-111111111111"}""", Encoding.UTF8, "application/json") });
            if (path == "/api/v1/sessions")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"id":"44444444-4444-4444-4444-444444444444"}""", Encoding.UTF8, "application/json") });
            if (path.EndsWith("/interactions", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"run_id":"run_bus_1","turn_id":"turn_1"}""", Encoding.UTF8, "application/json") });
            if (path == "/api/v1/runs/run_bus_1/stream")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("data: {\"kind\":\"answer.delta\",\"delta\":\"Plan from Core\"}\ndata: {\"kind\":\"run.completed\",\"finish_reason\":\"stop\"}\n", Encoding.UTF8, "text/event-stream") });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class BlockingChannelTransport : INodeBusTransport
    {
        private readonly System.Threading.Channels.Channel<WireEnvelope> _inbound = System.Threading.Channels.Channel.CreateUnbounded<WireEnvelope>();
        private readonly SemaphoreSlim _sentSignal = new(0);
        public ConcurrentQueue<WireEnvelope> SentFrames { get; } = new();
        public bool IsConnected { get; private set; }

        public Task ConnectAsync(string wsUrl, string bearerToken, CancellationToken cancellationToken = default)
        {
            IsConnected = true;
            return Task.CompletedTask;
        }

        public Task SendAsync(WireEnvelope envelope, CancellationToken cancellationToken = default)
        {
            SentFrames.Enqueue(envelope);
            _sentSignal.Release();
            return Task.CompletedTask;
        }

        public async Task<WireEnvelope?> ReceiveAsync(CancellationToken cancellationToken = default)
        {
            if (await _inbound.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false)
                && _inbound.Reader.TryRead(out var frame))
            {
                return frame;
            }
            return null;
        }

        public void EnqueueInbound(WireEnvelope frame) => _inbound.Writer.TryWrite(frame);
        public void CompleteInbound() => _inbound.Writer.TryComplete();

        public async Task<WireEnvelope> WaitForSentFrameAsync(string frameType, CancellationToken ct)
        {
            while (true)
            {
                var found = SentFrames.FirstOrDefault(f => f.Type == frameType);
                if (found is not null) return found;
                await _sentSignal.WaitAsync(ct).ConfigureAwait(false);
            }
        }

        public Task CloseAsync(CancellationToken cancellationToken = default) { IsConnected = false; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { IsConnected = false; return ValueTask.CompletedTask; }
    }

    private sealed class GatedLongRunningAdapter(TaskCompletionSource<bool> gateResolved) : IExternalAgentAdapter
    {
        public string AgentId => "gated_agent";
        public string AdapterKind => "acp";
        public string DisplayName => "Gated Agent";
        public IReadOnlyList<string> Capabilities => ["acp", "tool_approval"];

        public Task<ExternalAgentDescriptor> ProbeAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new ExternalAgentDescriptor { AgentId = AgentId, AdapterKind = AdapterKind, DisplayName = DisplayName, Available = true });

        public async Task<ExternalAgentRunResult> ExecuteAsync(ExternalAgentRunRequest request, Func<string, ValueTask> onDelta, CancellationToken cancellationToken = default)
        {
            var ok = request.OnPermissionRequired is not null
                && await request.OnPermissionRequired(new ExternalAgentPermissionRequest("Write file", "Modify src/App.cs", "diff_approval"), cancellationToken).ConfigureAwait(false);
            gateResolved.TrySetResult(ok);
            await onDelta(ok ? "Applied!" : "Denied!");
            return new ExternalAgentRunResult { Ok = ok, Summary = ok ? "Applied!" : "Denied!", SessionRef = "real_ext_sess_777" };
        }
    }
}
