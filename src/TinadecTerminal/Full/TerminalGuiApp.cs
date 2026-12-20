#if TINADEC_FULL_PROFILE
#pragma warning disable CS0618 // Terminal.Gui TextView deprecation notice; kept zero-extra-package in v2.6
using System.Collections.ObjectModel;
using System.Text;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;

namespace TinadecTerminal.Full;

/// <summary>
/// Detachable native .NET Terminal UI built on Terminal.Gui v2.6.0.
/// Pure presentation shell attaching to the always-on TinadecCore daemon:
/// - Top status bar (Project, Mode, Session, Backend, Daemon state)
/// - Toggleable left sidebar (F2: Workspaces, Modes, Local External Agents)
/// - Live streaming transcript view
/// - Bottom multiline composer + Send/Detach controls
/// - Modal real-time Gate / Approval dialog wired to Core approvals
/// Closing/detaching (Ctrl+Q or /detach) leaves the always-on backend &amp; Denv node running uninterrupted.
/// </summary>
public sealed class TerminalGuiApp
{
    private readonly TuiStateController _controller;

    public TerminalGuiApp(TuiStateController controller)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    public Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        using IApplication app = Application.Create();
        app.Init();

        using Window window = new()
        {
            Title = "TinadecTerminal (Detachable Native .NET TUI — Ctrl+Q Detach)",
            BorderStyle = LineStyle.Single,
        };

        var headerLabel = new Label
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = 1,
            Text = BuildHeaderText(),
        };

        var sidebarFrame = new FrameView
        {
            Title = "Workbench (F2)",
            X = 0,
            Y = 1,
            Width = 28,
            Height = Dim.Fill(6),
            Visible = true,
        };

        var modeItems = new ObservableCollection<string>(Enum.GetNames<WorkMode>());
        var modesList = new ListView
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = 8,
            Source = new ListWrapper<string>(modeItems),
        };
        modesList.SelectedItem = (int)_controller.ActiveMode;

        var agentNames = _controller.ExternalAgents?.ListAdapters().Select(a => a.AgentId).ToList()
            ?? ["antigravity", "claude_code", "codex", "opencode", "gemini", "cursor", "copilot"];
        var agentsLabel = new Label
        {
            X = 0,
            Y = 9,
            Width = Dim.Fill(),
            Height = 1,
            Text = "External Agents (/agent):",
        };
        var agentsList = new ListView
        {
            X = 0,
            Y = 10,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            Source = new ListWrapper<string>(new ObservableCollection<string>(agentNames)),
        };

        sidebarFrame.Add(modesList, agentsLabel, agentsList);

        var transcriptFrame = new FrameView
        {
            Title = "Conversation & Live Stream",
            X = Pos.Right(sidebarFrame),
            Y = 1,
            Width = Dim.Fill(),
            Height = Dim.Fill(6),
        };

        var transcriptView = new TextView
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            ReadOnly = true,
            WordWrap = true,
            Text = BuildInitialTranscript(),
        };
        transcriptFrame.Add(transcriptView);

        var composerFrame = new FrameView
        {
            Title = "Prompt / Slash Command (/mode /sessions /resume /new /agent /daemon /help /detach)",
            X = 0,
            Y = Pos.AnchorEnd(5),
            Width = Dim.Fill(),
            Height = 4,
        };

        var inputView = new TextView
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(14),
            Height = Dim.Fill(),
            WordWrap = true,
        };

        var sendButton = new Button
        {
            Text = "_Send",
            X = Pos.AnchorEnd(12),
            Y = 0,
            Width = 11,
        };

        composerFrame.Add(inputView, sendButton);

        var busy = 0;

        var statusBar = new StatusBar(
        [
            new Shortcut(Key.Q.WithCtrl, "Detach", () => app.RequestStop()),
            new Shortcut(Key.F2, "Sidebar", () =>
            {
                sidebarFrame.Visible = !sidebarFrame.Visible;
                transcriptFrame.X = sidebarFrame.Visible ? Pos.Right(sidebarFrame) : 0;
                window.SetNeedsLayout();
            }),
            new Shortcut(Key.Enter.WithCtrl, "Send", () => TriggerSend()),
        ]);

        window.Add(headerLabel, sidebarFrame, transcriptFrame, composerFrame, statusBar);

        void AppendTranscript(string text)
        {
            app.Invoke(() =>
            {
                transcriptView.Text = (transcriptView.Text ?? string.Empty) + text;
                transcriptView.MoveEnd();
                headerLabel.Text = BuildHeaderText();
            });
        }

        // Wire live TinadecCore approval prompts to modal Terminal.Gui dialog
        _controller.Engine?.SetApprovalHandler((approval, ct) =>
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = ct.Register(() => tcs.TrySetResult(false));
            app.Invoke(() =>
            {
                var choice = MessageBox.Query(
                    app,
                    approval.Title,
                    $"{approval.Summary}\n\nApproval ID: {approval.ApprovalId}",
                    "Approve",
                    "Reject");
                tcs.TrySetResult(choice == 0);
            });
            return tcs.Task;
        });

        modesList.Accepting += (_, args) =>
        {
            var idx = modesList.SelectedItem;
            if (idx is >= 0 && idx < modeItems.Count && _controller.TrySelectMode(modeItems[idx.Value]))
            {
                args.Handled = true;
                AppendTranscript($"\n[system] Mode switched to {_controller.ActiveMode}.\n");
            }
        };

        agentsList.Accepting += (_, args) =>
        {
            var idx = agentsList.SelectedItem;
            if (idx is >= 0 && idx < agentNames.Count)
            {
                args.Handled = true;
                inputView.Text = $"/agent {agentNames[idx.Value]} ";
                inputView.SetFocus();
                inputView.MoveEnd();
            }
        };

        void TriggerSend()
        {
            var text = (inputView.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(text))
                return;
            if (Interlocked.Exchange(ref busy, 1) != 0)
                return;

            inputView.Text = string.Empty;
            AppendTranscript($"\n> {text}\n");

            _ = Task.Run(async () =>
            {
                try
                {
                    var streamed = false;
                    var reply = await _controller.HandleInputAsync(
                        text,
                        onStreamDelta: chunk =>
                        {
                            streamed = true;
                            AppendTranscript(chunk);
                            return ValueTask.CompletedTask;
                        },
                        cancellationToken: cancellationToken).ConfigureAwait(false);

                    if (!streamed && !string.IsNullOrEmpty(reply))
                        AppendTranscript(reply + "\n");
                    else if (streamed)
                        AppendTranscript("\n");

                    if (_controller.ShouldExit)
                        app.Invoke(() => app.RequestStop());
                }
                catch (Exception ex)
                {
                    AppendTranscript($"\n[error] {ex.Message}\n");
                }
                finally
                {
                    Interlocked.Exchange(ref busy, 0);
                    app.Invoke(() => headerLabel.Text = BuildHeaderText());
                }
            }, cancellationToken);
        }

        sendButton.Accepting += (_, args) =>
        {
            args.Handled = true;
            TriggerSend();
        };

        using var cancelReg = cancellationToken.Register(() => app.Invoke(() => app.RequestStop()));
        inputView.SetFocus();
        app.Run(window);
        return Task.FromResult(0);
    }

    private string BuildHeaderText()
    {
        var proj = _controller.ActiveProject?.Name ?? "workspace";
        var backend = _controller.Backend == ExecutionBackend.ProviderProxy
            ? "Proxy:ZeroKey"
            : $"Core:{(_controller.Engine?.LastDiscoveredCoreUrl ?? "daemon")}";
        var daemonState = _controller.DaemonManager is not null && _controller.DaemonManager.IsRunning(out var m) && m is not null
            ? $"PID {m.Pid}"
            : "standalone";
        var shortSid = _controller.SessionId.Length > 8 ? _controller.SessionId[..8] : _controller.SessionId;
        return $" Project: {proj} | Mode: {_controller.ActiveMode} | Session: {shortSid} | {backend} | Daemon: {daemonState}";
    }

    private string BuildInitialTranscript()
    {
        var sb = new StringBuilder();
        sb.AppendLine("TinadecTerminal · Native .NET 11 Terminal UI (attached to always-on TinadecCore backend)");
        sb.AppendLine("Detach with Ctrl+Q or /detach — background daemon & Denv node keep running.");
        sb.AppendLine("Type a prompt, or try /mode, /sessions, /resume, /new, /agent <id> <prompt>, /daemon, /help.");
        foreach (var msg in _controller.Messages)
        {
            sb.AppendLine($"\n[{msg.Role}] {msg.Content}");
        }
        return sb.ToString();
    }
}
#endif
