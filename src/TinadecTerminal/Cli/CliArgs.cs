using TinadecTerminal.Security;

namespace TinadecTerminal.Cli;

public sealed record ParsedCliCommand
{
    public required string Command { get; init; } // tui | join | node | status | probe | help | version
    public string? PositionalArg { get; init; }
    public string Ring { get; init; } = "hand"; // hand | brain
    public bool RingExplicit { get; init; }
    public AccessPresetKind Preset { get; init; } = AccessPresetKind.SelfHand;
    public bool StrictOptIn { get; init; }
    public string? ServerUrl { get; init; }
    public string? WorkspacePath { get; init; }
    public string? NodeName { get; init; }
    public string? ProviderProxyUrl { get; init; }
    public bool JsonOutput { get; init; }
    public bool Offline { get; init; }
    public string? Error { get; init; }
}

public static class CliArgs
{
    public static ParsedCliCommand Parse(string[] args)
    {
        if (args.Length == 0)
        {
            return new ParsedCliCommand { Command = "tui" };
        }

        var first = args[0].Trim().ToLowerInvariant();
        var command = first switch
        {
            "join" => "join",
            "node" => "node",
            "status" => "status",
            "probe" => "probe",
            "tui" => "tui",
            "-h" or "--help" or "help" => "help",
            "-v" or "--version" or "version" => "version",
            _ => string.Empty,
        };

        if (string.IsNullOrEmpty(command))
        {
            return new ParsedCliCommand
            {
                Command = "help",
                Error = $"Unknown command '{args[0]}'. Expected: join, node, status, probe, tui, help, version.",
            };
        }

        string? positional = null;
        var ring = "hand";
        var ringExplicit = false;
        var preset = AccessPresetKind.SelfHand;
        var strictOptIn = false;
        string? serverUrl = null;
        string? workspacePath = null;
        string? nodeName = null;
        string? proxyUrl = null;
        var json = false;
        var offline = false;

        for (var i = 1; i < args.Length; i++)
        {
            var token = args[i];
            switch (token)
            {
                case "--hand":
                    ring = "hand";
                    ringExplicit = true;
                    break;
                case "--brain":
                    ring = "brain";
                    ringExplicit = true;
                    break;
                case "--preset":
                    if (i + 1 >= args.Length)
                        return ErrorResult(command, "Missing value for --preset (self-hand|personal-peer|team-shared).");
                    if (!AccessPresetPolicy.TryParsePreset(args[++i], out preset))
                        return ErrorResult(command, $"Invalid preset '{args[i]}'. Expected: self-hand, personal-peer, team-shared.");
                    break;
                case "--strict":
                    strictOptIn = true;
                    break;
                case "--server":
                    if (i + 1 >= args.Length) return ErrorResult(command, "Missing value for --server.");
                    serverUrl = args[++i];
                    break;
                case "--workspace":
                case "-w":
                    if (i + 1 >= args.Length) return ErrorResult(command, "Missing value for --workspace.");
                    workspacePath = args[++i];
                    break;
                case "--name":
                    if (i + 1 >= args.Length) return ErrorResult(command, "Missing value for --name.");
                    nodeName = args[++i];
                    break;
                case "--proxy":
                    if (i + 1 >= args.Length) return ErrorResult(command, "Missing value for --proxy.");
                    proxyUrl = args[++i];
                    break;
                case "--json":
                    json = true;
                    break;
                case "--offline":
                    offline = true;
                    break;
                default:
                    if (token.StartsWith('-'))
                        return ErrorResult(command, $"Unknown option '{token}'.");
                    if (positional is null)
                        positional = token;
                    else
                        return ErrorResult(command, $"Unexpected extra argument '{token}'.");
                    break;
            }
        }

        if (command == "join" && string.IsNullOrWhiteSpace(positional))
            return ErrorResult(command, "Usage: tinadec join <code> [--hand|--brain] [--preset self-hand|personal-peer|team-shared]");

        return new ParsedCliCommand
        {
            Command = command,
            PositionalArg = positional,
            Ring = ring,
            RingExplicit = ringExplicit,
            Preset = preset,
            StrictOptIn = strictOptIn,
            ServerUrl = serverUrl,
            WorkspacePath = workspacePath,
            NodeName = nodeName,
            ProviderProxyUrl = proxyUrl,
            JsonOutput = json,
            Offline = offline,
        };
    }

    private static ParsedCliCommand ErrorResult(string command, string message) =>
        new() { Command = command, Error = message };
}
