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
}
