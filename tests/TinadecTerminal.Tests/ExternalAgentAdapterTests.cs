using System.Text;
using TinadecTerminal.ExternalAgents;
using TinadecTerminal.Probe;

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

    private sealed class MockStdioFactory(Func<string, IReadOnlyList<string>, string, IReadOnlyDictionary<string, string?>, MockStdioProcess> factory) : IStdioProcessFactory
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
    public async Task ExternalAgentRegistry_DiscoversCompileTimeAdapters()
    {
        var runner = new StubRunner(new Dictionary<string, CommandRunResult>
        {
            ["claude"] = new(0, "1.0.50", ""),
            ["codex"] = new(0, "0.31.0", ""),
            ["opencode"] = new(0, "0.5.0", ""),
        });

        var registry = ExternalAgentRegistry.CreateDefault(runner);
        var discovered = await registry.DiscoverAllAsync();

        Assert.Equal(5, discovered.Count); // claude_code, codex, opencode, gemini, acp:opencode
        Assert.True(discovered.Single(a => a.AgentId == "claude_code").Available);
        Assert.True(discovered.Single(a => a.AgentId == "codex").Available);
        Assert.True(discovered.Single(a => a.AgentId == "acp:opencode").Available);
        Assert.Equal("acp", discovered.Single(a => a.AgentId == "acp:opencode").AdapterKind);
        Assert.False(discovered.Single(a => a.AgentId == "gemini").Available);
    }

    [Fact]
    public async Task CliProcessAdapter_StreamsOutputAndStripsNodeTokenFromChildEnv()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tinadec_cli_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var factory = new MockStdioFactory((_, _, _, _) => new MockStdioProcess("Refactored module successfully."));
            var adapter = CliProcessAdapter.CreateClaudeCode(factory: factory);

            var deltas = new List<string>();
            var result = await adapter.ExecuteAsync(
                new ExternalAgentRunRequest
                {
                    DispatchId = "disp_1",
                    Prompt = "Fix unit test",
                    WorkingDirectory = tempDir,
                    SessionRef = "sess_abc",
                },
                chunk =>
                {
                    deltas.Add(chunk);
                    return ValueTask.CompletedTask;
                });

            Assert.True(result.Ok);
            Assert.Equal("Refactored module successfully.", result.Summary);
            Assert.Equal("claude", factory.LastFileName);
            Assert.Contains("--resume", factory.LastArgs!);
            Assert.Contains("sess_abc", factory.LastArgs!);
            Assert.Null(factory.LastEnv!["TINADEC_NODE_TOKEN"]);
            Assert.Null(factory.LastEnv!["DENV_NODE_TOKEN"]);
            Assert.Equal("Refactored module successfully.", string.Concat(deltas));
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task AcpStdioAdapter_ExchangesJsonRpcInitializePromptAndStreamingDeltas()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"tinadec_acp_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var acpWireOut = string.Join('\n',
                """{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2026-01"}}""",
                """{"jsonrpc":"2.0","method":"session/update","params":{"delta":"Step 1: inspect "}}""",
                """{"jsonrpc":"2.0","method":"notifications/delta","params":{"text":"Step 2: patched."}}""",
                """{"jsonrpc":"2.0","id":2,"result":{"sessionId":"acp-sess-42","summary":"Done"}}""");

            MockStdioProcess? proc = null;
            var factory = new MockStdioFactory((_, _, _, _) => proc = new MockStdioProcess(acpWireOut));
            var adapter = new AcpStdioAdapter("opencode", "OpenCode ACP", "opencode", ["acp"], processFactory: factory);

            var deltas = new List<string>();
            var result = await adapter.ExecuteAsync(
                new ExternalAgentRunRequest
                {
                    DispatchId = "disp_acp_1",
                    Prompt = "Add health check",
                    WorkingDirectory = tempDir,
                },
                chunk =>
                {
                    deltas.Add(chunk);
                    return ValueTask.CompletedTask;
                });

            Assert.True(result.Ok);
            Assert.Equal("acp-sess-42", result.SessionRef);
            Assert.Equal("Step 1: inspect Step 2: patched.", result.Summary);
            Assert.Equal(2, deltas.Count);
            Assert.Contains("\"method\":\"initialize\"", proc!.CapturedStdIn);
            Assert.Contains("\"method\":\"session/prompt\"", proc.CapturedStdIn);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
