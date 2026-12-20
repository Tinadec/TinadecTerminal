using System.Runtime.InteropServices;

namespace TinadecTerminal.Probe;

/// <summary>
/// Hardware, OS, toolchain, and external Agent CLI environment prober.
/// Zero manual config required (01-architecture-and-boundaries.zh-CN.md anti-complexity rule #2).
/// </summary>
public sealed class EnvironmentProber
{
    private static readonly (string Name, string Command, string[] Args)[] ToolchainSpecs =
    [
        ("git", "git", ["--version"]),
        ("dotnet", "dotnet", ["--version"]),
        ("node", "node", ["--version"]),
        ("bun", "bun", ["--version"]),
        ("python", "python", ["--version"]),
        ("python3", "python3", ["--version"]),
        ("rg", "rg", ["--version"]),
        ("docker", "docker", ["--version"]),
    ];

    private static readonly (string AgentId, string AdapterKind, string DisplayName, string Command, string[] VersionArgs, string[] Capabilities)[] ExternalCliSpecs =
    [
        ("antigravity", "cli_stdio", "Antigravity CLI", "agy", ["--version"], ["code_edit", "shell", "streaming", "session_resume", "multimodal"]),
        ("claude_code", "cli_stdio", "Claude Code", "claude", ["--version"], ["code_edit", "shell", "mcp", "streaming", "session_resume"]),
        ("codex", "cli_stdio", "Codex CLI", "codex", ["--version"], ["code_edit", "shell", "sandbox", "streaming", "session_resume"]),
        ("opencode", "cli_stdio", "OpenCode", "opencode", ["--version"], ["code_edit", "shell", "acp", "streaming", "session_resume"]),
        ("gemini", "cli_stdio", "Gemini CLI", "gemini", ["--version"], ["code_edit", "shell", "streaming", "session_resume"]),
        ("cursor", "cli_stdio", "Cursor Agent CLI", "cursor-agent", ["--version"], ["code_edit", "shell", "streaming", "session_resume"]),
        ("copilot", "cli_stdio", "GitHub Copilot CLI", "copilot", ["--version"], ["code_edit", "shell", "streaming", "session_resume"]),
    ];

    private readonly ICommandRunner _runner;
    private readonly TimeSpan _probeTimeout;

    public EnvironmentProber(ICommandRunner? runner = null, TimeSpan? probeTimeout = null)
    {
        _runner = runner ?? new ProcessCommandRunner();
        _probeTimeout = probeTimeout ?? TimeSpan.FromSeconds(3);
    }

    public async Task<EnvironmentProbeSnapshot> ProbeAsync(CancellationToken cancellationToken = default)
    {
        var toolchainsTask = ProbeToolchainsAsync(cancellationToken);
        var agentsTask = ProbeExternalAgentsAsync(cancellationToken);
        var gpusTask = ProbeGpusAsync(cancellationToken);

        await Task.WhenAll(toolchainsTask, agentsTask, gpusTask).ConfigureAwait(false);

        var memoryInfo = GC.GetGCMemoryInfo();
        var totalMemMb = memoryInfo.TotalAvailableMemoryBytes > 0
            ? memoryInfo.TotalAvailableMemoryBytes / (1024 * 1024)
            : 0;

        return new EnvironmentProbeSnapshot
        {
            Os = DetectNormalizedOs(),
            OsDescription = RuntimeInformation.OSDescription,
            Arch = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
            Hostname = Environment.MachineName,
            CpuCores = Environment.ProcessorCount,
            TotalMemoryMb = totalMemMb,
            Gpus = gpusTask.Result,
            Toolchains = toolchainsTask.Result,
            ExternalAgents = agentsTask.Result,
            ProbedAtUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
    }

    public static string DetectNormalizedOs()
    {
        if (OperatingSystem.IsWindows()) return "windows";
        if (OperatingSystem.IsMacOS()) return "macos";
        if (OperatingSystem.IsLinux()) return "linux";
        return RuntimeInformation.OSDescription.ToLowerInvariant();
    }

    private async Task<IReadOnlyList<ToolchainInfo>> ProbeToolchainsAsync(CancellationToken ct)
    {
        var tasks = ToolchainSpecs.Select(async spec =>
        {
            var res = await _runner.RunAsync(spec.Command, spec.Args, timeout: _probeTimeout, cancellationToken: ct).ConfigureAwait(false);
            var available = !res.NotFound && !res.TimedOut && res.ExitCode == 0;
            var firstLine = ExtractFirstLine(!string.IsNullOrWhiteSpace(res.StdOut) ? res.StdOut : res.StdErr);
            return new ToolchainInfo
            {
                Name = spec.Name,
                Available = available,
                Version = available ? firstLine : string.Empty,
                Path = available ? spec.Command : string.Empty,
            };
        });

        var raw = await Task.WhenAll(tasks).ConfigureAwait(false);

        // Collapse python / python3 so only one "python" entry is surfaced if either is available.
        var list = new List<ToolchainInfo>(raw.Length);
        ToolchainInfo? python = null;
        foreach (var item in raw)
        {
            if (item.Name is "python" or "python3")
            {
                if (python is null || (!python.Available && item.Available))
                {
                    python = item with { Name = "python" };
                }
                continue;
            }
            list.Add(item);
        }
        if (python is not null)
            list.Add(python);

        return list;
    }

    private async Task<IReadOnlyList<ExternalAgentProbeInfo>> ProbeExternalAgentsAsync(CancellationToken ct)
    {
        var tasks = ExternalCliSpecs.Select(async spec =>
        {
            var res = await _runner.RunAsync(spec.Command, spec.VersionArgs, timeout: _probeTimeout, cancellationToken: ct).ConfigureAwait(false);
            var available = !res.NotFound && !res.TimedOut && res.ExitCode == 0;
            var firstLine = ExtractFirstLine(!string.IsNullOrWhiteSpace(res.StdOut) ? res.StdOut : res.StdErr);
            return new ExternalAgentProbeInfo
            {
                AgentId = spec.AgentId,
                AdapterKind = spec.AdapterKind,
                DisplayName = spec.DisplayName,
                Command = spec.Command,
                Version = available ? firstLine : string.Empty,
                Capabilities = spec.Capabilities,
                Available = available,
            };
        });

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task<IReadOnlyList<GpuInfo>> ProbeGpusAsync(CancellationToken ct)
    {
        var gpus = new List<GpuInfo>();

        // 1. NVIDIA via nvidia-smi (cross-platform)
        var nvidia = await _runner.RunAsync(
            "nvidia-smi",
            ["--query-gpu=name,memory.total", "--format=csv,noheader,nounits"],
            timeout: _probeTimeout,
            cancellationToken: ct).ConfigureAwait(false);

        if (!nvidia.NotFound && !nvidia.TimedOut && nvidia.ExitCode == 0 && !string.IsNullOrWhiteSpace(nvidia.StdOut))
        {
            foreach (var line in nvidia.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var parts = line.Split(',', StringSplitOptions.TrimEntries);
                if (parts.Length >= 1 && !string.IsNullOrWhiteSpace(parts[0]))
                {
                    long? vram = parts.Length >= 2 && long.TryParse(parts[1], out var mb) ? mb : null;
                    gpus.Add(new GpuInfo { Name = parts[0], Vendor = "nvidia", VramMb = vram });
                }
            }
            if (gpus.Count > 0) return gpus;
        }

        // 2. macOS Apple Silicon / Metal GPU via system_profiler
        if (OperatingSystem.IsMacOS())
        {
            var mac = await _runner.RunAsync(
                "system_profiler",
                ["SPDisplaysDataType"],
                timeout: _probeTimeout,
                cancellationToken: ct).ConfigureAwait(false);
            if (!mac.NotFound && !mac.TimedOut && mac.ExitCode == 0 && !string.IsNullOrWhiteSpace(mac.StdOut))
            {
                foreach (var line in mac.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (line.StartsWith("Chipset Model:", StringComparison.OrdinalIgnoreCase))
                    {
                        var name = line["Chipset Model:".Length..].Trim();
                        if (!string.IsNullOrWhiteSpace(name))
                            gpus.Add(new GpuInfo { Name = name, Vendor = name.Contains("Apple", StringComparison.OrdinalIgnoreCase) ? "apple" : "unknown" });
                    }
                }
            }
            return gpus;
        }

        // 3. AMD ROCm on Linux
        if (OperatingSystem.IsLinux())
        {
            var rocm = await _runner.RunAsync("rocm-smi", ["--showproductname"], timeout: _probeTimeout, cancellationToken: ct).ConfigureAwait(false);
            if (!rocm.NotFound && !rocm.TimedOut && rocm.ExitCode == 0 && !string.IsNullOrWhiteSpace(rocm.StdOut))
            {
                foreach (var line in rocm.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (line.Contains("Card series:", StringComparison.OrdinalIgnoreCase) || line.Contains("Card model:", StringComparison.OrdinalIgnoreCase))
                    {
                        var idx = line.IndexOf(':');
                        var name = idx >= 0 ? line[(idx + 1)..].Trim() : line;
                        if (!string.IsNullOrWhiteSpace(name))
                            gpus.Add(new GpuInfo { Name = name, Vendor = "amd" });
                    }
                }
            }
            return gpus;
        }

        // 4. Windows fallback via powershell CIM Win32_VideoController (fast, no legacy wmic dependency)
        if (OperatingSystem.IsWindows())
        {
            var win = await _runner.RunAsync(
                "powershell",
                ["-NoProfile", "-Command", "(Get-CimInstance Win32_VideoController | Select-Object -ExpandProperty Name) -join \"`n\""],
                timeout: _probeTimeout,
                cancellationToken: ct).ConfigureAwait(false);
            if (!win.NotFound && !win.TimedOut && win.ExitCode == 0 && !string.IsNullOrWhiteSpace(win.StdOut))
            {
                foreach (var line in win.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var vendor = line.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ? "nvidia"
                        : line.Contains("AMD", StringComparison.OrdinalIgnoreCase) || line.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ? "amd"
                        : line.Contains("Intel", StringComparison.OrdinalIgnoreCase) ? "intel"
                        : "unknown";
                    gpus.Add(new GpuInfo { Name = line, Vendor = vendor });
                }
            }
        }

        return gpus;
    }

    private static string ExtractFirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var idx = text.IndexOfAny(['\r', '\n']);
        var line = idx >= 0 ? text[..idx] : text;
        return line.Trim();
    }
}
