using TinadecTerminal.Security;

namespace TinadecTerminal.Cli;

public sealed record ParsedCliCommand
{
    public required string Command { get; init; } // tui | join | node | daemon | workspace | exec | status | probe | help | version
    public string? SubCommand { get; init; }
    public string? PositionalArg { get; init; }
    public string Ring { get; init; } = "hand"; // hand | brain
    public bool RingExplicit { get; init; }
    public AccessPresetKind Preset { get; init; } = AccessPresetKind.SelfHand;
    public bool StrictOptIn { get; init; }
    public string? ServerUrl { get; init; }
    public string? WorkspacePath { get; init; }
    public string? WorkspaceId { get; init; }
    public string? NodeName { get; init; }
    public string? ProviderProxyUrl { get; init; }
    public string? CoreUrl { get; init; }
    public string? ResumeSession { get; init; }
    public string? AgentId { get; init; }
    public string? Mode { get; init; }
    public int? TailLines { get; init; }
    public bool NoAutoStart { get; init; }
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
            "daemon" => "daemon",
            "workspace" or "ws" => "workspace",
            "exec" or "run" => "exec",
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
                Error = $"Unknown command '{args[0]}'. Expected: join, node, daemon, workspace, exec, status, probe, tui, help, version.",
            };
        }

        string? subCommand = null;
        string? positional = null;
        var ring = "hand";
        var ringExplicit = false;
        var preset = AccessPresetKind.SelfHand;
        var strictOptIn = false;
        string? serverUrl = null;
        string? workspacePath = null;
        string? workspaceId = null;
        string? nodeName = null;
        string? proxyUrl = null;
        string? coreUrl = null;
        string? resumeSession = null;
        string? agentId = null;
        string? mode = null;
        int? tailLines = null;
        var noAutoStart = false;
        var json = false;
        var offline = false;

        var startIdx = 1;
        if (command is "daemon" or "workspace" && args.Length > 1 && !args[1].StartsWith('-'))
        {
            subCommand = args[1].Trim().ToLowerInvariant();
            startIdx = 2;
        }

        for (var i = startIdx; i < args.Length; i++)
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
                case "--id":
                    if (i + 1 >= args.Length) return ErrorResult(command, "Missing value for --id.");
                    workspaceId = args[++i];
                    break;
                case "--name":
                    if (i + 1 >= args.Length) return ErrorResult(command, "Missing value for --name.");
                    nodeName = args[++i];
                    break;
                case "--proxy":
                    if (i + 1 >= args.Length) return ErrorResult(command, "Missing value for --proxy.");
                    proxyUrl = args[++i];
                    break;
                case "--core":
                    if (i + 1 >= args.Length) return ErrorResult(command, "Missing value for --core.");
                    coreUrl = args[++i];
                    break;
                case "--resume":
                case "-r":
                    if (i + 1 < args.Length && !args[i + 1].StartsWith('-'))
                        resumeSession = args[++i];
                    else
                        resumeSession = "last";
                    break;
                case "--agent":
                case "-a":
                    if (i + 1 >= args.Length) return ErrorResult(command, "Missing value for --agent.");
                    agentId = args[++i];
                    break;
                case "--mode":
                case "-m":
                    if (i + 1 >= args.Length) return ErrorResult(command, "Missing value for --mode.");
                    mode = args[++i];
                    break;
                case "--lines":
                case "-n":
                    if (i + 1 >= args.Length || !int.TryParse(args[++i], out var n) || n <= 0)
                        return ErrorResult(command, "Invalid positive integer for --lines.");
                    tailLines = n;
                    break;
                case "--no-auto-start":
                    noAutoStart = true;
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
                    else if (command == "exec")
                        positional = positional + " " + token;
                    else
                        return ErrorResult(command, $"Unexpected extra argument '{token}'.");
                    break;
            }
        }

        if (command == "join" && string.IsNullOrWhiteSpace(positional))
            return ErrorResult(command, "Usage: tinadec join <code> [--hand|--brain] [--preset self-hand|personal-peer|team-shared]");

        if (command == "daemon" && string.IsNullOrWhiteSpace(subCommand))
            subCommand = "status";

        if (command == "daemon" && subCommand is not ("start" or "stop" or "status" or "logs" or "run"))
            return ErrorResult(command, $"Unknown daemon subcommand '{subCommand}'. Expected: start, stop, status, logs, run.");

        if (command == "workspace" && string.IsNullOrWhiteSpace(subCommand))
            subCommand = "ls";

        if (command == "workspace" && subCommand is not ("add" or "ls" or "list" or "rm" or "remove"))
            return ErrorResult(command, $"Unknown workspace subcommand '{subCommand}'. Expected: add, ls, rm.");

        if (command == "workspace" && subCommand is "add" or "rm" or "remove" && string.IsNullOrWhiteSpace(positional))
            return ErrorResult(command, $"Usage: tinadec workspace {subCommand} <path-or-id>");

        if (command == "exec" && string.IsNullOrWhiteSpace(positional))
            return ErrorResult(command, "Usage: tinadec exec <prompt> [--agent <id>] [--mode <mode>] [--workspace <path>]");

        return new ParsedCliCommand
        {
            Command = command,
            SubCommand = subCommand,
            PositionalArg = positional,
            Ring = ring,
            RingExplicit = ringExplicit,
            Preset = preset,
            StrictOptIn = strictOptIn,
            ServerUrl = serverUrl,
            WorkspacePath = workspacePath,
            WorkspaceId = workspaceId,
            NodeName = nodeName,
            ProviderProxyUrl = proxyUrl,
            CoreUrl = coreUrl,
            ResumeSession = resumeSession,
            AgentId = agentId,
            Mode = mode,
            TailLines = tailLines,
            NoAutoStart = noAutoStart,
            JsonOutput = json,
            Offline = offline,
        };
    }

    private static ParsedCliCommand ErrorResult(string command, string message) =>
        new() { Command = command, Error = message };
}
