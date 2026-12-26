using System.Collections.Concurrent;
using System.Text;
using TinadecTerminal.ExternalAgents;
using TinadecTerminal.Probe;
using TinadecTerminal.Security;

namespace TinadecTerminal.Tests;

public sealed class ExternalAgentAdapterTests
{
    private sealed class MockStdioProcess : IStdioProcess
    {
        private readonly MemoryStream _stdinStream = new();
        private readonly int _exitCode;
        public string CapturedStdIn => Encoding.UTF8.GetString(_stdinStream.ToArray());

        public MockStdioProcess(string stdoutContent, string stderrContent = "", int exitCode = 0)
        {
            _exitCode = exitCode;
            StandardInput = new StreamWriter(_stdinStream, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            StandardOutput = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(stdoutContent)));
            StandardError = new StreamReader(new MemoryStream(Encoding.UTF8.GetBytes(stderrContent)));
        }

        public StreamWriter StandardInput { get; }
        public StreamReader StandardOutput { get; }
        public StreamReader StandardError { get; }
        public Task<int> WaitForExitAsync(CancellationToken cancellationToken = default) => Task.FromResult(_exitCode);
        public void Kill() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class InteractiveAcpMockProcess : IStdioProcess
    {
        private readonly System.IO.Pipes.AnonymousPipeServerStream _outWrite;
        private readonly System.IO.Pipes.AnonymousPipeClientStream _outRead;
        private readonly System.IO.Pipes.AnonymousPipeServerStream _inWrite;
        private readonly System.IO.Pipes.AnonymousPipeClientStream _inRead;
        private readonly StreamWriter _serverOut;
        private readonly TaskCompletionSource<int> _exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> ReceivedFromClient { get; } = new();

        public InteractiveAcpMockProcess()
        {
            _outWrite = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
            _outRead = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, _outWrite.GetClientHandleAsString());
            _inWrite = new System.IO.Pipes.AnonymousPipeServerStream(System.IO.Pipes.PipeDirection.Out);
            _inRead = new System.IO.Pipes.AnonymousPipeClientStream(System.IO.Pipes.PipeDirection.In, _inWrite.GetClientHandleAsString());

            _serverOut = new StreamWriter(_outWrite, new UTF8Encoding(false)) { AutoFlush = true };
            StandardInput = new StreamWriter(_inWrite, new UTF8Encoding(false)) { AutoFlush = true };
            StandardOutput = new StreamReader(_outRead, Encoding.UTF8);
            StandardError = new StreamReader(new MemoryStream());

            _ = Task.Run(PumpServerAsync);
        }

        public StreamWriter StandardInput { get; }
        public StreamReader StandardOutput { get; }
        public StreamReader StandardError { get; }
        public Task<int> WaitForExitAsync(CancellationToken cancellationToken = default) => _exitTcs.Task.WaitAsync(cancellationToken);
        public void Kill() => _exitTcs.TrySetResult(0);

        private async Task PumpServerAsync()
        {
            using var serverIn = new StreamReader(_inRead, Encoding.UTF8);
            long promptId = 3;
            while (await serverIn.ReadLineAsync() is { } line)
            {
                ReceivedFromClient.Enqueue(line);
                using var doc = System.Text.Json.JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.TryGetProperty("method", out var m))
                {
                    var method = m.GetString();
                    var id = root.TryGetProperty("id", out var idEl) ? idEl.GetInt64() : 0;
                    if (method == "initialize")
                    {
                        await _serverOut.WriteLineAsync($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"protocolVersion\":1,\"agentCapabilities\":{{\"loadSession\":true}}}}}}");
                    }
                    else if (method == "session/new")
                    {
                        await _serverOut.WriteLineAsync($"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"result\":{{\"sessionId\":\"acp-real-99\"}}}}");
                    }
                    else if (method == "session/prompt")
                    {
                        promptId = id;
                        await _serverOut.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":501,\"method\":\"fs/read_text_file\",\"params\":{\"path\":\"hello.txt\"}}");
                        await _serverOut.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":502,\"method\":\"fs/write_text_file\",\"params\":{\"path\":\"../bad.txt\",\"content\":\"x\"}}");
                        await _serverOut.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"id\":503,\"method\":\"session/request_permission\",\"params\":{\"toolCall\":{\"title\":\"Patch file\"},\"options\":[{\"optionId\":\"allow_once\",\"kind\":\"allow_once\"}]}}");
                    }
                }
                else if (root.TryGetProperty("id", out var rid) && rid.ValueKind == System.Text.Json.JsonValueKind.Number && rid.GetInt64() == 503)
                {
                    await _serverOut.WriteLineAsync("{\"jsonrpc\":\"2.0\",\"method\":\"session/update\",\"params\":{\"sessionId\":\"acp-real-99\",\"update\":{\"sessionUpdate\":\"agent_message_chunk\",\"content\":{\"type\":\"text\",\"text\":\"Bidi ACP OK\"}}}}");
                    await _serverOut.WriteLineAsync($"{{\"jsonrpc\":\"2.0\",\"id\":{promptId},\"result\":{{\"stopReason\":\"end_turn\"}}}}");
                    break;
                }
            }
            _serverOut.Dispose();
            _exitTcs.TrySetResult(0);
        }

        public ValueTask DisposeAsync()
        {
            try { StandardInput.Dispose(); } catch { }
            try { StandardOutput.Dispose(); } catch { }
            try { StandardError.Dispose(); } catch { }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class MockStdioFactory(Func<string, IReadOnlyList<string>, string, IReadOnlyDictionary<string, string?>, IStdioProcess> factory) : IStdioProcessFactory
    {
        public string? LastFileName { get; private set; }
        public IReadOnlyList<string>? LastArgs { get; private set; }
        public IReadOnlyDictionary<string, string?>? LastEnv { get; private set; }

        public IStdioProcess Start(
            string fileName,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            IReadOnlyDictionary<string, string?> environmentOverrides)
        {
            LastFileName = fileName;
            LastArgs = arguments;
            LastEnv = environmentOverrides;
            return factory(fileName, arguments, workingDirectory, environmentOverrides);
        }
    }

    private sealed class StubRunner(Dictionary<string, CommandRunResult> map) : ICommandRunner
    {
        public Task<CommandRunResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
            => Task.FromResult(map.TryGetValue(fileName, out var res) ? res : new CommandRunResult(-1, "", "not found", NotFound: true));
    }

    [Fact]
    public async Task ExternalAgentRegistry_DiscoversAllBuiltInAdaptersIncludingAntigravityCursorCopilotAndAcp()
    {
        var runner = new StubRunner(new Dictionary<string, CommandRunResult>
        {
            ["agy"] = new(0, "1.1.8", ""),
            ["claude"] = new(0, "1.0.50", ""),
            ["codex"] = new(0, "0.31.0", ""),
            ["opencode"] = new(0, "0.5.0", ""),
            ["cursor-agent"] = new(0, "0.9.0", ""),
            ["copilot"] = new(0, "1.2.0", ""),
        });

        var registry = ExternalAgentRegistry.CreateDefault(runner);
        var discovered = await registry.DiscoverAllAsync();

        Assert.Equal(11, discovered.Count);
        Assert.True(discovered.Single(a => a.AgentId == "antigravity").Available);
        Assert.True(discovered.Single(a => a.AgentId == "claude_code").Available);
        Assert.True(discovered.Single(a => a.AgentId == "codex").Available);
        Assert.True(discovered.Single(a => a.AgentId == "cursor").Available);
        Assert.True(discovered.Single(a => a.AgentId == "copilot").Available);
        Assert.True(discovered.Single(a => a.AgentId == "acp:opencode").Available);
        Assert.Equal("acp", discovered.Single(a => a.AgentId == "acp:opencode").AdapterKind);
        Assert.False(discovered.Single(a => a.AgentId == "gemini").Available);

        // Verify alias lookup
        Assert.True(registry.TryGet("agy", out var agy) && agy!.AgentId == "antigravity");
        Assert.True(registry.TryGet("cursor-agent", out var cur) && cur!.AgentId == "cursor");
        Assert.True(registry.TryGet("gh-copilot", out var cop) && cop!.AgentId == "copilot");
    }

    [Fact]
    public async Task CliProcessAdapter_ParsesAntigravityAndCodexStreamJsonAndCapturesRealSessionIds()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tinadec_cli_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // 1. Antigravity (`agy --output-format stream-json --conversation ...`)
            var agyOut = string.Join('\n',
                """{"conversation_id":"conv_agy_777","step_type":"planner","text_delta":"Antigravity inspected "}""",
                """{"conversation_id":"conv_agy_777","text_delta":"the repo."}""");
            var agyFactory = new MockStdioFactory((_, _, _, _) => new MockStdioProcess(agyOut));
            var agyAdapter = CliProcessAdapter.CreateAntigravity(factory: agyFactory);

            var agyDeltas = new List<string>();
            var agyRes = await agyAdapter.ExecuteAsync(
                new ExternalAgentRunRequest { DispatchId = "d1", Prompt = "Check", WorkingDirectory = tempDir, SessionRef = "prev_conv" },
                chunk => { agyDeltas.Add(chunk); return ValueTask.CompletedTask; });

            Assert.True(agyRes.Ok);
            Assert.Equal("conv_agy_777", agyRes.SessionRef);
            Assert.Equal("Antigravity inspected the repo.", agyRes.Summary);
            Assert.Equal("agy", agyFactory.LastFileName);
            Assert.Contains("--conversation", agyFactory.LastArgs!);
            Assert.Contains("prev_conv", agyFactory.LastArgs!);
            Assert.Null(agyFactory.LastEnv!["TINADEC_NODE_TOKEN"]);

            // 2. Codex (`codex exec --json` + `file_change` artifact + `exec resume`)
            var codexOut = string.Join('\n',
                """{"type":"thread.started","thread_id":"th_codex_55"}""",
                """{"type":"item.completed","item":{"type":"file_change","changes":[{"path":"src/Main.cs"}]}}""",
                """{"type":"item.completed","item":{"type":"agent_message","text":"Patched Main.cs"}}""");
            var codexFactory = new MockStdioFactory((_, _, _, _) => new MockStdioProcess(codexOut));
            var codexAdapter = CliProcessAdapter.CreateCodex(factory: codexFactory);

            var events = new List<ExternalAgentEvent>();
            var codexRes = await codexAdapter.ExecuteAsync(
                new ExternalAgentRunRequest
                {
                    DispatchId = "d2",
                    Prompt = "Patch",
                    WorkingDirectory = tempDir,
                    SessionRef = "th_prev",
                    OnEvent = evt => { events.Add(evt); return ValueTask.CompletedTask; },
                },
                _ => ValueTask.CompletedTask);

            Assert.True(codexRes.Ok);
            Assert.Equal("th_codex_55", codexRes.SessionRef);
            Assert.Contains("resume", codexFactory.LastArgs!);
            Assert.Contains(events, e => e.Kind == ExternalAgentEventKinds.Artifact && e.ArtifactUri == "src/Main.cs");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Theory]
    [InlineData("", 0, "acp_incomplete")]
    [InlineData("cancelled", 0, "cancelled")]
    [InlineData("end_turn", 1, "acp_nonzero_exit")]
    public async Task AcpStdioAdapter_PartialOutputDoesNotOverrideFailure(string stopReason, int exitCode, string errorCode)
    {
        var output = string.Join('\n',
            """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1}}""",
            """{"jsonrpc":"2.0","id":2,"result":{"sessionId":"cli_session"}}""",
            """{"jsonrpc":"2.0","method":"session/update","params":{"update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"partial"}}}}""",
            stopReason == "" ? "" : $"{{\"jsonrpc\":\"2.0\",\"id\":3,\"result\":{{\"stopReason\":\"{stopReason}\"}}}}");
        var factory = new MockStdioFactory((_, _, _, _) => new MockStdioProcess(output, exitCode: exitCode));
        var adapter = new AcpStdioAdapter("demo", "Demo", "demo", [], processFactory: factory);
        var result = await adapter.ExecuteAsync(new ExternalAgentRunRequest
        {
            DispatchId = "dispatch", Prompt = "Check", WorkingDirectory = Path.GetTempPath(),
        }, _ => ValueTask.CompletedTask);
        Assert.False(result.Ok);
        Assert.Equal(errorCode, result.ErrorCode);
    }

    [Theory]
    [InlineData("ask")]
    [InlineData("auto-approve")]
    public async Task CliProcessAdapter_DenvStandardWriteDoesNotBypassVendorPermissions(string mode)
    {
        var factory = new MockStdioFactory((_, _, _, _) => new MockStdioProcess("done"));
        foreach (var adapter in new[] { CliProcessAdapter.CreateAntigravity(factory: factory),
            CliProcessAdapter.CreateCursor(factory: factory), CliProcessAdapter.CreateCopilot(factory: factory) })
        {
            var result = await adapter.ExecuteAsync(new ExternalAgentRunRequest
            {
                DispatchId = "dispatch", Prompt = "Check", WorkingDirectory = Path.GetTempPath(), PermissionMode = mode,
            }, _ => ValueTask.CompletedTask);
            Assert.True(result.Ok);
            Assert.DoesNotContain(factory.LastArgs!, arg => arg is "--dangerously-skip-permissions" or "--allow-all" or "--no-ask-user" or "--force");
        }
    }

    [Fact]
    public async Task CliProcessAdapter_DoesNotInventAResumeSessionFromTheDispatchId()
    {
        var factory = new MockStdioFactory((_, _, _, _) => new MockStdioProcess("plain answer"));
        var result = await CliProcessAdapter.CreateCodex(factory: factory).ExecuteAsync(new ExternalAgentRunRequest
        {
            DispatchId = "dispatch", Prompt = "Check", WorkingDirectory = Path.GetTempPath(),
        }, _ => ValueTask.CompletedTask);
        Assert.True(result.Ok);
        Assert.Equal("plain answer", result.Summary);
        Assert.Null(result.SessionRef);
    }

    [Fact]
    public async Task AcpHostCallbacks_CannotBypassPermissionOrGrantPermanentTrust()
    {
        var root = Directory.CreateTempSubdirectory("tinadec_acp_");
        try
        {
            var output = string.Join('\n',
                """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":1}}""",
                """{"jsonrpc":"2.0","id":2,"result":{"sessionId":"cli_session"}}""",
                """{"jsonrpc":"2.0","id":21,"method":"fs/write_text_file","params":{"path":"blocked.txt","content":"blocked"}}""",
                """{"jsonrpc":"2.0","id":22,"method":"session/request_permission","params":{"toolCall":{"kind":"execute"},"options":[{"kind":"allow_always","optionId":"forever"},{"kind":"allow_once","optionId":"once"}]}}""",
                """{"jsonrpc":"2.0","id":23,"method":"session/request_permission","params":{"toolCall":{"kind":"edit"},"options":[{"kind":"allow_always","optionId":"forever"}]}}""",
                """{"jsonrpc":"2.0","id":3,"result":{"stopReason":"end_turn"}}""");
            var process = new MockStdioProcess(output);
            var factory = new MockStdioFactory((_, _, _, _) => process);
            var adapter = new AcpStdioAdapter("demo", "Demo", "demo", [], processFactory: factory);
            var result = await adapter.ExecuteAsync(new ExternalAgentRunRequest
            {
                DispatchId = "d", Prompt = "Inspect", WorkingDirectory = root.FullName,
                OnPermissionRequired = (permission, _) => Task.FromResult(permission.Risk == OperationRiskLevel.HighRiskShell),
            }, _ => ValueTask.CompletedTask);

            Assert.True(result.Ok);
            Assert.False(File.Exists(Path.Combine(root.FullName, "blocked.txt")));
            Assert.Contains("\"optionId\":\"once\"", process.CapturedStdIn);
            Assert.DoesNotContain("\"optionId\":\"forever\"", process.CapturedStdIn);
            Assert.Contains("\"outcome\":\"cancelled\"", process.CapturedStdIn);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task AcpStdioAdapter_ExchangesFullBidirectionalHandshakeFsCallbacksAndPermissionGate()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tinadec_acp_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        File.WriteAllText(Path.Combine(tempDir, "hello.txt"), "workspace-secret-text");
        try
        {
            InteractiveAcpMockProcess? proc = null;
            var factory = new MockStdioFactory((_, _, _, _) => proc = new InteractiveAcpMockProcess());
            var adapter = new AcpStdioAdapter("opencode", "OpenCode ACP", "opencode", ["acp"], processFactory: factory);

            var permAsked = false;
            var deltas = new List<string>();
            var result = await adapter.ExecuteAsync(
                new ExternalAgentRunRequest
                {
                    DispatchId = "disp_acp_1",
                    Prompt = "Add health check",
                    WorkingDirectory = tempDir,
                    OnPermissionRequired = (req, _) =>
                    {
                        permAsked = req.Title == "Patch file";
                        return Task.FromResult(true);
                    },
                },
                chunk =>
                {
                    deltas.Add(chunk);
                    return ValueTask.CompletedTask;
                });

            Assert.True(result.Ok);
            Assert.Equal("acp-real-99", result.SessionRef);
            Assert.Equal("Bidi ACP OK", result.Summary);
            Assert.True(permAsked);
            Assert.Contains(proc!.ReceivedFromClient, l => l.Contains("workspace-secret-text", StringComparison.Ordinal));
            Assert.Contains(proc.ReceivedFromClient, l => l.Contains("-32001", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
