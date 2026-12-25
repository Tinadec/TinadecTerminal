using System.Text.Json;
using System.Text.Json.Serialization;
using TinadecTerminal.Bus;
using TinadecTerminal.Security;

namespace TinadecTerminal.Cli;

public sealed record AuthorizedWorkspaceConfig
{
    [JsonPropertyName("workspace_id")]
    public required string WorkspaceId { get; init; }

    [JsonPropertyName("path")]
    public required string Path { get; init; }
}

public sealed record TerminalNodeConfig
{
    [JsonPropertyName("node_id")]
    public string NodeId { get; init; } = string.Empty;

    [JsonPropertyName("node_name")]
    public string NodeName { get; init; } = Environment.MachineName;

    [JsonPropertyName("node_token")]
    public string NodeToken { get; init; } = string.Empty;

    [JsonPropertyName("space_id")]
    public string SpaceId { get; init; } = string.Empty;

    [JsonPropertyName("space_name")]
    public string SpaceName { get; init; } = string.Empty;

    [JsonPropertyName("server_url")]
    public string ServerUrl { get; init; } = "https://denv.tinadec.dev";

    [JsonPropertyName("ws_url")]
    public string WsUrl { get; init; } = string.Empty;

    /// <summary>
    /// Server-advertised application ping interval. 0 means unset; readers fall back to 15s.
    /// Missing on existing config files, so load must not rewrite them.
    /// </summary>
    [JsonPropertyName("heartbeat_interval_ms")]
    public long HeartbeatIntervalMs { get; init; }

    [JsonPropertyName("ring")]
    public string Ring { get; init; } = "hand"; // hand | brain

    [JsonPropertyName("preset")]
    public string Preset { get; init; } = "self-hand"; // self-hand | personal-peer | team-shared

    [JsonPropertyName("strict_opt_in")]
    public bool StrictOptIn { get; init; }

    [JsonPropertyName("provider_proxy_url")]
    public string ProviderProxyUrl { get; init; } = string.Empty;

    [JsonPropertyName("workspaces")]
    public List<AuthorizedWorkspaceConfig> Workspaces { get; init; } = [];
}

public sealed class NodeConfigStore
{
    private readonly string _configPath;

    public NodeConfigStore(string? configPath = null)
    {
        if (!string.IsNullOrWhiteSpace(configPath))
        {
            _configPath = configPath;
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            _configPath = Path.Combine(home, ".tinadec", "terminal", "config.json");
        }
    }

    public string ConfigPath => _configPath;

    public TerminalNodeConfig Load()
    {
        if (!File.Exists(_configPath))
            return new TerminalNodeConfig();

        var json = File.ReadAllText(_configPath);
        return JsonSerializer.Deserialize(json, TerminalJsonContext.Default.TerminalNodeConfig)
            ?? new TerminalNodeConfig();
    }

    public void Save(TerminalNodeConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (!string.IsNullOrWhiteSpace(config.WsUrl))
            SecurityGuards.EnsureNoTokenInUrlQuery(config.WsUrl);
        if (!string.IsNullOrWhiteSpace(config.ServerUrl))
            SecurityGuards.EnsureNoTokenInUrlQuery(config.ServerUrl);

        var dir = Path.GetDirectoryName(_configPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var json = JsonSerializer.Serialize(config, TerminalJsonContext.Indented.TerminalNodeConfig);
        var tmp = _configPath + ".tmp";
        File.WriteAllText(tmp, json);
        File.Move(tmp, _configPath, overwrite: true);
    }
}
