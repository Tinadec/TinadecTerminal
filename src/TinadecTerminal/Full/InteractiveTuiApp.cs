#if TINADEC_FULL_PROFILE
namespace TinadecTerminal.Full;

/// <summary>
/// Line-oriented interactive terminal fallback (used when stdin/stdout are redirected or in automated tests).
/// Full interactive TTY sessions attach via <see cref="TerminalGuiApp"/> (Terminal.Gui v2).
/// </summary>
public sealed class InteractiveTuiApp
{
    private readonly TuiStateController _controller;
    private readonly TextReader _input;
    private readonly TextWriter _output;

    public InteractiveTuiApp(TuiStateController controller, TextReader? input = null, TextWriter? output = null)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
        _input = input ?? Console.In;
        _output = output ?? Console.Out;
    }

    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        RenderBanner();

        while (!_controller.ShouldExit && !cancellationToken.IsCancellationRequested)
        {
            if (_controller.PendingGate is { } gate)
            {
                await _output.WriteLineAsync($"\n[GATE:{gate.GateKind}] {gate.Title} — {gate.Summary}").ConfigureAwait(false);
                await _output.WriteAsync("Approve gate? [y/n] > ").ConfigureAwait(false);
            }
            else
            {
                var proj = _controller.ActiveProject?.Name ?? "workspace";
                var backendTag = _controller.Backend == ExecutionBackend.ProviderProxy ? "Proxy:ZeroKey" : "TinadecCore";
                await _output.WriteAsync($"\n[{proj} | {_controller.ActiveMode} | {backendTag}] > ").ConfigureAwait(false);
            }

            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
            var line = await _input.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                break;

            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed))
                continue;

            var streamedAny = false;
            var response = await _controller.HandleInputAsync(
                trimmed,
                onStreamDelta: async chunk =>
                {
                    streamedAny = true;
                    await _output.WriteAsync(chunk).ConfigureAwait(false);
                    await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
                },
                cancellationToken: cancellationToken).ConfigureAwait(false);

            if (!streamedAny && !string.IsNullOrEmpty(response))
            {
                await _output.WriteLineAsync(response).ConfigureAwait(false);
            }
            else if (streamedAny)
            {
                await _output.WriteLineAsync().ConfigureAwait(false);
            }
        }

        return 0;
    }

    private void RenderBanner()
    {
        var proj = _controller.ActiveProject?.Name ?? "workspace";
        var backendTag = _controller.Backend == ExecutionBackend.ProviderProxy
            ? "ProviderProxy (zero local key)"
            : "TinadecCore (always-on backend)";

        _output.WriteLine("======================================================================");
        _output.WriteLine("  TinadecTerminal (Full Profile)  ·  Unified .NET 11 CLI + TUI");
        _output.WriteLine($"  Project : {proj}  |  Mode : {_controller.ActiveMode}  |  Backend : {backendTag}");
        _output.WriteLine("  Modes   : Solo · Plan · Team · Spec · Review · Correction · ArtEx");
        _output.WriteLine("  Commands: /mode  /project  /sessions  /resume  /new  /agent  /daemon  /help  /detach");
        _output.WriteLine("======================================================================");
    }
}
#endif
