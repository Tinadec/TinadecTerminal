using System.Text.Json.Serialization;

namespace TinadecTerminal.Probe;

public sealed record GpuInfo
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("vendor")]
    public string Vendor { get; init; } = "unknown";

    [JsonPropertyName("vram_mb")]
    public long? VramMb { get; init; }
}

public sealed record ToolchainInfo
{
    [JsonPropertyName("name")]
    public required string Name { get; init; }

    [JsonPropertyName("available")]
    public bool Available { get; init; }

    [JsonPropertyName("version")]
    public string Version { get; init; } = string.Empty;

    [JsonPropertyName("path")]
    public string Path { get; init; } = string.Empty;
}

public sealed record ExternalAgentProbeInfo
{
    [JsonPropertyName("agent_id")]
    public required string AgentId { get; init; }

    [JsonPropertyName("adapter_kind")]
    public required string AdapterKind { get; init; } // acp | cli_stdio

    [JsonPropertyName("display_name")]
    public required string DisplayName { get; init; }

    [JsonPropertyName("command")]
    public required string Command { get; init; }

    [JsonPropertyName("version")]
    public string Version { get; init; } = string.Empty;

    [JsonPropertyName("capabilities")]
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    [JsonPropertyName("available")]
    public bool Available { get; init; }
}

public sealed record EnvironmentProbeSnapshot
{
    [JsonPropertyName("os")]
    public required string Os { get; init; }

    [JsonPropertyName("os_description")]
    public required string OsDescription { get; init; }

    [JsonPropertyName("arch")]
    public required string Arch { get; init; }

    [JsonPropertyName("hostname")]
    public required string Hostname { get; init; }

    [JsonPropertyName("cpu_cores")]
    public int CpuCores { get; init; }

    [JsonPropertyName("total_memory_mb")]
    public long TotalMemoryMb { get; init; }

    [JsonPropertyName("gpus")]
    public IReadOnlyList<GpuInfo> Gpus { get; init; } = [];

    [JsonPropertyName("toolchains")]
    public IReadOnlyList<ToolchainInfo> Toolchains { get; init; } = [];

    [JsonPropertyName("external_agents")]
    public IReadOnlyList<ExternalAgentProbeInfo> ExternalAgents { get; init; } = [];

    [JsonPropertyName("probed_at")]
    public long ProbedAtUnixMs { get; init; }
}
