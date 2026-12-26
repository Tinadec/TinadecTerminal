using System.Text;
using System.Text.Json;
using TinadecTerminal.Probe;
using TinadecTerminal.Security;
using TinadecTerminal.Tools;

namespace TinadecTerminal.Tests;

public sealed class SandboxedToolHostTests : IDisposable
{
    private readonly string _workspaceRoot;
    private readonly string _outsideFile;

    public SandboxedToolHostTests()
    {
        _workspaceRoot = Path.Combine(Path.GetTempPath(), $"tinadec_ws_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspaceRoot);
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, "src"));
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, ".git", "hooks"));
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, ".tinadec", "state"));
        Directory.CreateDirectory(Path.Combine(_workspaceRoot, ".tinadec", "config"));
        File.WriteAllText(Path.Combine(_workspaceRoot, "src", "hello.txt"), "line1\nneedle_here\nline3");

        _outsideFile = Path.Combine(Path.GetTempPath(), $"tinadec_outside_{Guid.NewGuid():N}.txt");
        File.WriteAllText(_outsideFile, "TOP_SECRET_OUTSIDE");
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_workspaceRoot)) Directory.Delete(_workspaceRoot, recursive: true); } catch { }
        try { if (File.Exists(_outsideFile)) File.Delete(_outsideFile); } catch { }
    }

    private sealed class EchoRunner : ICommandRunner
    {
        public string? LastWorkingDir { get; private set; }
        public Task<CommandRunResult> RunAsync(string fileName, IReadOnlyList<string> arguments, string? workingDirectory = null, IReadOnlyDictionary<string, string>? environment = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            LastWorkingDir = workingDirectory;
            return Task.FromResult(new CommandRunResult(0, $"{fileName} {string.Join(' ', arguments)}", ""));
        }
    }

    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public async Task FileTools_ReadWriteListAndSearchInsideWorkspace()
    {
        var host = SandboxedToolHost.CreateDefault(new EchoRunner());
        host.RegisterWorkspace(new WorkspaceBoundary("proj1", _workspaceRoot));

        var writeRes = await host.InvokeAsync("proj1", "file_write", Args("""{"path":"src/new.txt","content":"hello terminal\nsecond line"}"""));
        Assert.True(writeRes.Ok);

        var readRes = await host.InvokeAsync("proj1", "file_read", Args("""{"path":"src/new.txt"}"""));
        Assert.True(readRes.Ok);
        Assert.Contains("hello terminal", readRes.Preview);

        var listRes = await host.InvokeAsync("proj1", "file_list", Args("""{"path":"src"}"""));
        Assert.True(listRes.Ok);
        Assert.Contains("src/new.txt", listRes.Preview);

        var searchRes = await host.InvokeAsync("proj1", "text_search", Args("""{"query":"needle_here"}"""));
        Assert.True(searchRes.Ok);
        Assert.Contains("src/hello.txt:2:", searchRes.Preview);
    }

    [Fact]
    public async Task FileTools_BlockTraversalGitMetadataAndProtectedTinadecStorage()
    {
        var host = SandboxedToolHost.CreateDefault(new EchoRunner());
        host.RegisterWorkspace(new WorkspaceBoundary("proj1", _workspaceRoot));

        // Path traversal escape via ..
        var escapeRead = await host.InvokeAsync("proj1", "file_read", Args(JsonSerializer.Serialize(new { path = _outsideFile })));
        Assert.False(escapeRead.Ok);
        Assert.Equal("workspace_boundary_violation", escapeRead.ErrorCode);

        var relEscape = await host.InvokeAsync("proj1", "file_read", Args("""{"path":"../outside.txt"}"""));
        Assert.False(relEscape.Ok);
        Assert.Equal("workspace_boundary_violation", relEscape.ErrorCode);

        // .git/hooks & .git/config write blocked
        var gitHookWrite = await host.InvokeAsync("proj1", "file_write", Args("""{"path":".git/hooks/pre-commit","content":"echo pwn"}"""));
        Assert.False(gitHookWrite.Ok);
        Assert.Equal("workspace_boundary_violation", gitHookWrite.ErrorCode);

        var gitConfigWrite = await host.InvokeAsync("proj1", "file_write", Args("""{"path":".git/config","content":"[core]"}"""));
        Assert.False(gitConfigWrite.Ok);
        Assert.Equal("workspace_boundary_violation", gitConfigWrite.ErrorCode);

        // .tinadec/state blocked, but .tinadec/config allowed
        var internalWrite = await host.InvokeAsync("proj1", "file_write", Args("""{"path":".tinadec/state/hack.txt","content":"nope"}"""));
        Assert.False(internalWrite.Ok);
        Assert.Equal("workspace_boundary_violation", internalWrite.ErrorCode);

        var configWrite = await host.InvokeAsync("proj1", "file_write", Args("""{"path":".tinadec/config/ok.toml","content":"ok=true"}"""));
        Assert.True(configWrite.Ok);
    }

    [Fact]
    public async Task ShellAndGitTools_EnforceWorkspaceConfinementAndValidation()
    {
        var runner = new EchoRunner();
        var host = SandboxedToolHost.CreateDefault(runner);
        host.RegisterWorkspace(new WorkspaceBoundary("proj1", _workspaceRoot));

        var okRun = await host.InvokeAsync("proj1", "shell_exec", Args("""{"executable":"dotnet","arguments":["--version"],"working_directory":"src"}"""));
        Assert.True(okRun.Ok);
        Assert.Equal(Path.Combine(_workspaceRoot, "src"), runner.LastWorkingDir);

        // Escaping working_directory rejected
        var badCwd = await host.InvokeAsync("proj1", "shell_exec", Args("""{"executable":"dotnet","arguments":["--version"],"working_directory":".."}"""));
        Assert.False(badCwd.Ok);
        Assert.Equal("workspace_boundary_violation", badCwd.ErrorCode);

        // NUL byte rejected
        var badArg = await host.InvokeAsync("proj1", "shell_exec", Args("{\"executable\":\"dotnet\",\"arguments\":[\"a\\u0000b\"]}"));
        Assert.False(badArg.Ok);
        Assert.Equal("invalid_arguments", badArg.ErrorCode);

        // Invalid timeout rejected
        var badTimeout = await host.InvokeAsync("proj1", "shell_exec", Args("""{"executable":"dotnet","timeout_ms":99999999}"""));
        Assert.False(badTimeout.Ok);
        Assert.Equal("invalid_arguments", badTimeout.ErrorCode);

        // Guest principal strictly denied
        var guestCall = await host.InvokeAsync("proj1", "git_status", Args("{}"), PrincipalRole.Guest);
        Assert.False(guestCall.Ok);
        Assert.Equal("guest_forbidden", guestCall.ErrorCode);
    }

    [Fact]
    public void TruncatePreview_RespectsMaxLenAndMaxLinesCaps()
    {
        var manyLines = string.Join('\n', Enumerable.Range(1, 100).Select(i => $"line {i}"));
        var truncatedLines = SandboxedToolHost.TruncatePreview(manyLines);
        Assert.Contains("[truncated]", truncatedLines);
        Assert.True(truncatedLines.Split('\n').Length <= SandboxedToolHost.MaxToolOutputPreviewLines + 1);

        var longText = new string('x', 5000);
        var truncatedChars = SandboxedToolHost.TruncatePreview(longText);
        Assert.Contains("[truncated]", truncatedChars);
        Assert.True(truncatedChars.Length <= SandboxedToolHost.MaxToolOutputPreviewLen + 20);
    }

    [Fact]
    public async Task FileEditTool_AppliesAtomicMultiEditReturnsDiffAndEnforcesGuards()
    {
        var host = SandboxedToolHost.CreateDefault(new EchoRunner());
        host.RegisterWorkspace(new WorkspaceBoundary("proj1", _workspaceRoot));
        await File.WriteAllTextAsync(Path.Combine(_workspaceRoot, "src", "App.cs"), "var a = 1;\nvar b = 2;\nvar c = 3;\n");

        var editRes = await host.InvokeAsync("proj1", "file_edit", Args("""
            {
              "path": "src/App.cs",
              "edits": [
                { "old_string": "var a = 1;", "new_string": "var a = 10;" },
                { "old_string": "var c = 3;", "new_string": "var c = 30;" }
              ]
            }
            """));
        Assert.True(editRes.Ok);
        Assert.Contains("--- a/src/App.cs", editRes.Preview);
        Assert.Contains("+var a = 10;", editRes.Preview);

        var disk = await File.ReadAllTextAsync(Path.Combine(_workspaceRoot, "src", "App.cs"));
        Assert.Contains("var a = 10;", disk);
        Assert.Contains("var c = 30;", disk);

        // Missing target must fail without modifying file
        var missingRes = await host.InvokeAsync("proj1", "file_edit", Args("""{"path":"src/App.cs","old_string":"nonexistent","new_string":"x"}"""));
        Assert.False(missingRes.Ok);
        Assert.Equal("edit_target_not_found", missingRes.ErrorCode);

        // .git write forbidden
        var gitEdit = await host.InvokeAsync("proj1", "file_edit", Args("""{"path":".git/config","old_string":"a","new_string":"b"}"""));
        Assert.False(gitEdit.Ok);
        Assert.Equal("workspace_boundary_violation", gitEdit.ErrorCode);
    }

    [Fact]
    public async Task PtyOutput_PreservesSplitUtf8AndSubsequentOutputUntilEof()
    {
        var text = new string('a', 4093) + "\U00020000" + new string('b', 4095) + "末尾";
        using var source = new MemoryStream([.. Encoding.UTF8.GetBytes(text), 0xe4, 0xb8]);
        var output = new StringBuilder();
        await PtySessionManager.ReadOutputAsync(source, (chars, count) => output.Append(chars, 0, count));
        Assert.Equal(text + "\uFFFD", output.ToString());
    }

    [Fact]
    public void PtyOutput_TruncatedHistoryDoesNotBeginWithHalfOfASurrogatePair()
    {
        var tail = new string('x', PtySessionManager.MaxRingBufferChars - 1);
        var history = new StringBuilder("\U00020000");
        var truncated = false;
        PtySessionManager.AppendBounded(history, tail, ref truncated);
        Assert.True(truncated);
        Assert.Equal(tail, history.ToString());
        PtySessionManager.AppendBounded(history, "\U00020000" + tail, ref truncated);
        Assert.Equal(tail, history.ToString());
    }
    [Fact]
    public async Task PtyTools_RunNativePtySessionInsideWorkspaceAndCleanup()
    {
        if (!PtySessionManager.IsNativePtySupported)
            return;

        var host = SandboxedToolHost.CreateDefault(new EchoRunner());
        host.RegisterWorkspace(new WorkspaceBoundary("proj1", _workspaceRoot));
        try
        {
            var startArgs = OperatingSystem.IsWindows()
                ? Args("""{"executable":"cmd.exe","arguments":["/d","/c","echo PTY_HELLO_42"],"initial_wait_ms":400}""")
                : Args("""{"executable":"/bin/sh","arguments":["-c","echo PTY_HELLO_42"],"initial_wait_ms":400}""");

            var startRes = await host.InvokeAsync("proj1", "pty_start", startArgs);
            Assert.True(startRes.Ok, startRes.ErrorMessage);
            Assert.Contains("session_id=", startRes.Preview);

            var sessionId = startRes.Preview.Split(' ', '\n')[0]["session_id=".Length..];
            var readRes = await host.InvokeAsync("proj1", "pty_read", Args($$"""{"session_id":"{{sessionId}}","wait_ms":200}"""));
            Assert.True(readRes.Ok);
            var combined = startRes.Preview + "\n" + readRes.Preview;
            Assert.Contains("PTY_HELLO_42", combined);
            Assert.Contains("PTY_HELLO_42", host.PtySessions.Read(sessionId, consumeUnread: false).Output);
            Assert.DoesNotContain("PTY_HELLO_42", host.PtySessions.Read(sessionId).Output);

            var killRes = await host.InvokeAsync("proj1", "pty_kill", Args($$"""{"session_id":"{{sessionId}}"}"""));
            Assert.True(killRes.Ok);
        }
        finally
        {
            host.PtySessions.Dispose();
        }
    }
}
