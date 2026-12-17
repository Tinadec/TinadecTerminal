using TinadecTerminal.Probe;

namespace TinadecTerminal.Tests;

public sealed class ProbeTests
{
    private sealed class FakeCommandRunner(Func<string, IReadOnlyList<string>, CommandRunResult> handler) : ICommandRunner
    {
        public Task<CommandRunResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory = null,
            IReadOnlyDictionary<string, string>? environment = null,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
            => Task.FromResult(handler(fileName, arguments));
    }

    [Fact]
    public async Task ProbeAsync_DetectsHardwareToolchainsGpusAndExternalClis()
    {
        var runner = new FakeCommandRunner((cmd, args) => cmd switch
        {
            "git" => new CommandRunResult(0, "git version 2.47.1", ""),
            "dotnet" => new CommandRunResult(0, "11.0.101", ""),
            "node" => new CommandRunResult(0, "v22.11.0", ""),
            "bun" => new CommandRunResult(0, "1.2.4", ""),
            "python" => new CommandRunResult(-1, "", "not found", NotFound: true),
            "python3" => new CommandRunResult(0, "Python 3.13.1", ""),
            "rg" => new CommandRunResult(0, "ripgrep 14.1.1\n-SIMD", ""),
            "docker" => new CommandRunResult(-1, "", "not found", NotFound: true),
            "claude" => new CommandRunResult(0, "1.0.42 (Claude Code)", ""),
            "codex" => new CommandRunResult(0, "codex-cli 0.28.0", ""),
            "opencode" => new CommandRunResult(-1, "", "not found", NotFound: true),
            "gemini" => new CommandRunResult(0, "0.9.3", ""),
            "nvidia-smi" => new CommandRunResult(0, "NVIDIA GeForce RTX 4090, 24564\nNVIDIA RTX A4000, 16384", ""),
            _ => new CommandRunResult(-1, "", "not found", NotFound: true),
        });

        var prober = new EnvironmentProber(runner);
        var snapshot = await prober.ProbeAsync();

        Assert.False(string.IsNullOrWhiteSpace(snapshot.Os));
        Assert.False(string.IsNullOrWhiteSpace(snapshot.Arch));
        Assert.True(snapshot.CpuCores >= 1);

        Assert.Equal(2, snapshot.Gpus.Count);
        Assert.Equal("NVIDIA GeForce RTX 4090", snapshot.Gpus[0].Name);
        Assert.Equal("nvidia", snapshot.Gpus[0].Vendor);
        Assert.Equal(24564, snapshot.Gpus[0].VramMb);

        var git = Assert.Single(snapshot.Toolchains, t => t.Name == "git");
        Assert.True(git.Available);
        Assert.Equal("git version 2.47.1", git.Version);

        var dotnet = Assert.Single(snapshot.Toolchains, t => t.Name == "dotnet");
        Assert.True(dotnet.Available);
        Assert.Equal("11.0.101", dotnet.Version);

        // python & python3 collapse into a single available "python" toolchain entry
        var python = Assert.Single(snapshot.Toolchains, t => t.Name == "python");
        Assert.True(python.Available);
        Assert.Equal("Python 3.13.1", python.Version);

        var docker = Assert.Single(snapshot.Toolchains, t => t.Name == "docker");
        Assert.False(docker.Available);

        var claude = Assert.Single(snapshot.ExternalAgents, a => a.AgentId == "claude_code");
        Assert.True(claude.Available);
        Assert.Equal("1.0.42 (Claude Code)", claude.Version);

        var codex = Assert.Single(snapshot.ExternalAgents, a => a.AgentId == "codex");
        Assert.True(codex.Available);

        var opencode = Assert.Single(snapshot.ExternalAgents, a => a.AgentId == "opencode");
        Assert.False(opencode.Available);

        var gemini = Assert.Single(snapshot.ExternalAgents, a => a.AgentId == "gemini");
        Assert.True(gemini.Available);
    }

    [Fact]
    public async Task ProbeAsync_HandlesAllMissingToolsGracefully()
    {
        var runner = new FakeCommandRunner((_, _) => new CommandRunResult(-1, "", "not found", NotFound: true));
        var prober = new EnvironmentProber(runner);

        var snapshot = await prober.ProbeAsync();

        Assert.Empty(snapshot.Gpus);
        Assert.All(snapshot.Toolchains, t => Assert.False(t.Available));
        Assert.All(snapshot.ExternalAgents, a => Assert.False(a.Available));
    }
}
