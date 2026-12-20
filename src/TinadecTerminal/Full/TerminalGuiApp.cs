#if TINADEC_FULL_PROFILE
#pragma warning disable CS0618 // Terminal.Gui TextView deprecation notice; kept zero-extra-package in v2.6
using System.Collections.ObjectModel;
using System.Diagnostics;
using Terminal.Gui.App;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using Terminal.Gui.Views;
using TinadecTerminal.ExternalAgents;
using TinadecTerminal.Full.Tui;

namespace TinadecTerminal.Full;

/// <summary>
/// Polished detachable native .NET Terminal UI built on Terminal.Gui v2.6.0.
/// Pure presentation shell attaching to the always-on TinadecCore daemon &amp; Denv node:
/// - Tinadec modern dark true-color theme (`TuiTheme`)
/// - Zero-flicker virtual-scrolling `RichTranscriptView` (Markdown, colored unified diffs, F3-foldable tool cards)
/// - Collapsible 4-section Workbench sidebar (`F2`): Live Core Sessions, Workspaces, 7 Modes, Probed External Agents
/// - Ergonomic composer: `Enter` sends, `Shift+Enter`/`Alt+Enter` newline, `Up`/`Down` history, `/` autocomplete popup
/// - Live animated activity spinner strip + `Esc` mid-run cancel + `/steer` mid-run guidance
/// - Styled dark Gate Approval modal dialog (`Approve` / `Reject`)
/// Detaching (`Ctrl+Q` / `/detach`) leaves the background daemon, Core sessions, and Denv bridge running uninterrupted.
/// </summary>
public sealed class TerminalGuiApp
{
    private static readonly string[] SpinnerFrames = ["⠋", "⠙", "⠹", "⠸", "⠼", "⠴", "⠦", "⠧", "⠇", "⠏"];

    private readonly TuiStateController _controller;
    private readonly TuiPromptHistory _history = new();
    private readonly TuiCommandCatalog _catalog = new();

    public TerminalGuiApp(TuiStateController controller)
    {
        _controller = controller ?? throw new ArgumentNullException(nameof(controller));
    }

    internal sealed class WorkbenchHandle : IDisposable
    {
        public required Window Window { get; init; }
        public required RichTranscriptView Transcript { get; init; }
        public required TextView ComposerInput { get; init; }
        public required FrameView Sidebar { get; init; }
        public required FrameView AutocompletePopup { get; init; }
        public required Label HeaderLabel { get; init; }
        public required Label ActivityLabel { get; init; }
        public required Action TriggerSend { get; init; }
        public required Action ToggleSidebar { get; init; }
        public required Action RefreshSidebarAsync { get; init; }
        public required Action UpdateAutocomplete { get; init; }
        public required Func<bool> AcceptTopSuggestion { get; init; }
        public required Action<bool> DisposeResources { get; init; }

        public void Dispose() => DisposeResources(true);
    }

    public Task<int> RunAsync(CancellationToken cancellationToken = default, string? driverName = null)
    {
        using IApplication app = Application.Create();
        app.Init(driverName);

        using var wb = BuildWorkbench(app, cancellationToken);
        wb.RefreshSidebarAsync();

        using var cancelReg = cancellationToken.Register(() => app.Invoke(() => app.RequestStop()));
        wb.ComposerInput.SetFocus();
        app.Run(wb.Window);
        return Task.FromResult(0);
    }

    internal WorkbenchHandle BuildWorkbench(IApplication app, CancellationToken cancellationToken)
    {
        var window = new Window
        {
            Title = " ◆ TinadecTerminal · Native .NET 11 Workbench ",
            BorderStyle = LineStyle.Single,
        };
        window.SetScheme(TuiTheme.CanvasScheme);

        // 1. Top Header Bar
        var headerLabel = new Label
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = 1,
            Text = BuildHeaderText(),
        };
        headerLabel.SetScheme(TuiTheme.HeaderScheme);

        // 2. Collapsible Left Workbench Sidebar (Sessions / Workspaces / Modes / Local External Agents)
        var sidebarFrame = new FrameView
        {
            Title = " Workbench [F2] ",
            X = 0,
            Y = 1,
            Width = 30,
            Height = Dim.Fill(7),
            Visible = true,
            BorderStyle = LineStyle.Rounded,
        };
        sidebarFrame.SetScheme(TuiTheme.SidebarScheme);

        var sessionEntries = new List<CoreSessionSummaryDto>();
        var sessionDisplay = new ObservableCollection<string>(["+ New Session"]);
        var sessionsHeader = new Label { X = 0, Y = 0, Width = Dim.Fill(), Height = 1, Text = " SESSIONS (Core)" };
        sessionsHeader.SetScheme(TuiTheme.HeaderScheme);
        var sessionsList = new ListView
        {
            X = 0,
            Y = 1,
            Width = Dim.Fill(),
            Height = 5,
            Source = new ListWrapper<string>(sessionDisplay),
        };
        sessionsList.SetScheme(TuiTheme.SidebarScheme);

        var workspaceDisplay = new ObservableCollection<string>(BuildWorkspaceLabels());
        var workspacesHeader = new Label { X = 0, Y = 6, Width = Dim.Fill(), Height = 1, Text = " WORKSPACES" };
        workspacesHeader.SetScheme(TuiTheme.HeaderScheme);
        var workspacesList = new ListView
        {
            X = 0,
            Y = 7,
            Width = Dim.Fill(),
            Height = 3,
            Source = new ListWrapper<string>(workspaceDisplay),
        };
        workspacesList.SetScheme(TuiTheme.SidebarScheme);

        var modeNames = Enum.GetNames<WorkMode>();
        var modeDisplay = new ObservableCollection<string>(BuildModeLabels());
        var modesHeader = new Label { X = 0, Y = 10, Width = Dim.Fill(), Height = 1, Text = " MODES (7)" };
        modesHeader.SetScheme(TuiTheme.HeaderScheme);
        var modesList = new ListView
        {
            X = 0,
            Y = 11,
            Width = Dim.Fill(),
            Height = 7,
            Source = new ListWrapper<string>(modeDisplay),
        };
        modesList.SetScheme(TuiTheme.SidebarScheme);
        modesList.SelectedItem = (int)_controller.ActiveMode;

        var agentDescriptors = new List<ExternalAgentDescriptor>(
            (_controller.ExternalAgents?.ListAdapters() ?? []).Select(a => new ExternalAgentDescriptor
            {
                AgentId = a.AgentId,
                AdapterKind = a.AdapterKind,
                DisplayName = a.DisplayName,
                Available = false,
            }));
        var agentDisplay = new ObservableCollection<string>(BuildAgentLabels(agentDescriptors));
        var agentsHeader = new Label { X = 0, Y = 18, Width = Dim.Fill(), Height = 1, Text = " EXTERNAL AGENTS" };
        agentsHeader.SetScheme(TuiTheme.HeaderScheme);
        var agentsList = new ListView
        {
            X = 0,
            Y = 19,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            Source = new ListWrapper<string>(agentDisplay),
        };
        agentsList.SetScheme(TuiTheme.SidebarScheme);

        sidebarFrame.Add(
            sessionsHeader, sessionsList,
            workspacesHeader, workspacesList,
            modesHeader, modesList,
            agentsHeader, agentsList);

        // 3. Main Rich Transcript Pane (Zero-Flicker Virtual Scroll)
        var transcriptFrame = new FrameView
        {
            Title = " Transcript · Markdown & Diff [PgUp/PgDn Scroll · F3 Fold Tools] ",
            X = Pos.Right(sidebarFrame),
            Y = 1,
            Width = Dim.Fill(),
            Height = Dim.Fill(7),
            BorderStyle = LineStyle.Rounded,
        };
        transcriptFrame.SetScheme(TuiTheme.CanvasScheme);

        var transcriptView = new RichTranscriptView
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
        };
        SeedInitialTranscript(transcriptView);
        transcriptFrame.Add(transcriptView);

        // 4. Live Animated Activity Strip (1 line above composer)
        var activityLabel = new Label
        {
            X = 0,
            Y = Pos.AnchorEnd(6),
            Width = Dim.Fill(),
            Height = 1,
            Text = BuildIdleActivityText(transcriptView.CollapseToolCards),
        };
        activityLabel.SetScheme(TuiTheme.StatusBarScheme);

        // 5. Bottom Multiline Composer
        var composerFrame = new FrameView
        {
            Title = " Prompt (Enter Send · Shift+Enter Newline · ↑↓ History · / Commands) ",
            X = 0,
            Y = Pos.AnchorEnd(5),
            Width = Dim.Fill(),
            Height = 4,
            BorderStyle = LineStyle.Rounded,
        };
        composerFrame.SetScheme(TuiTheme.ComposerScheme);

        var inputView = new TextView
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(13),
            Height = Dim.Fill(),
            WordWrap = true,
        };
        inputView.SetScheme(TuiTheme.ComposerScheme);

        var sendButton = new Button
        {
            Text = " Send ↵ ",
            X = Pos.AnchorEnd(11),
            Y = 0,
            Width = 10,
        };
        sendButton.SetScheme(TuiTheme.ComposerScheme);
        composerFrame.Add(inputView, sendButton);

        // 6. Floating Slash-Command Autocomplete Popup (positioned above composer)
        var activeSuggestions = new List<TuiCommandSuggestion>();
        var suggestionLabels = new ObservableCollection<string>();
        var autocompletePopup = new FrameView
        {
            Title = " Commands (Tab Accept · Esc Close) ",
            X = 1,
            Y = Pos.AnchorEnd(14),
            Width = Dim.Percent(70),
            Height = 8,
            Visible = false,
            BorderStyle = LineStyle.Rounded,
        };
        autocompletePopup.SetScheme(TuiTheme.PopupScheme);

        var autocompleteList = new ListView
        {
            X = 0,
            Y = 0,
            Width = Dim.Fill(),
            Height = Dim.Fill(),
            Source = new ListWrapper<string>(suggestionLabels),
        };
        autocompleteList.SetScheme(TuiTheme.PopupScheme);
        autocompletePopup.Add(autocompleteList);

        // 7. Bottom Status Bar
        var busy = 0;
        var spinnerIdx = 0;
        Stopwatch? runStopwatch = null;
        CancellationTokenSource? activeTurnCts = null;
        var activeRunLabel = string.Empty;

        void RefreshHeaderAndActivity()
        {
            headerLabel.Text = BuildHeaderText();
            if (Volatile.Read(ref busy) != 0 && runStopwatch is not null)
            {
                var frame = SpinnerFrames[spinnerIdx++ % SpinnerFrames.Length];
                activityLabel.SetScheme(TuiTheme.ActivityScheme);
                activityLabel.Text = $" {frame} {activeRunLabel} · {runStopwatch.Elapsed.TotalSeconds:F1}s · Esc cancel · /steer <guidance>";
            }
            else
            {
                activityLabel.SetScheme(TuiTheme.StatusBarScheme);
                activityLabel.Text = BuildIdleActivityText(transcriptView.CollapseToolCards);
            }
        }

        object? spinnerToken = app.AddTimeout(TimeSpan.FromMilliseconds(120), () =>
        {
            if (Volatile.Read(ref busy) != 0)
                RefreshHeaderAndActivity();
            return true;
        });

        void ToggleSidebar()
        {
            sidebarFrame.Visible = !sidebarFrame.Visible;
            transcriptFrame.X = sidebarFrame.Visible ? Pos.Right(sidebarFrame) : 0;
            window.SetNeedsLayout();
        }

        void UpdateAutocomplete()
        {
            var raw = inputView.Text ?? string.Empty;
            if (!raw.StartsWith('/') || raw.Contains('\n'))
            {
                if (autocompletePopup.Visible)
                {
                    autocompletePopup.Visible = false;
                    window.SetNeedsDraw();
                }
                return;
            }

            var matched = _catalog.Match(
                raw,
                _controller.Projects.Select(p => p.Name),
                agentDescriptors.Select(a => a.AgentId));

            activeSuggestions.Clear();
            activeSuggestions.AddRange(matched);
            suggestionLabels.Clear();
            foreach (var s in matched)
                suggestionLabels.Add($"{s.DisplayLabel,-22} {s.Description}");

            var show = matched.Count > 0;
            autocompletePopup.Visible = show;
            if (show)
            {
                autocompletePopup.Height = Math.Clamp(matched.Count + 2, 3, 9);
                autocompletePopup.Y = Pos.AnchorEnd(6 + Math.Clamp(matched.Count + 2, 3, 9));
                autocompleteList.SelectedItem = 0;
            }
            window.SetNeedsLayout();
            window.SetNeedsDraw();
        }

        bool AcceptTopSuggestion()
        {
            if (!autocompletePopup.Visible || activeSuggestions.Count == 0)
                return false;
            var idx = autocompleteList.SelectedItem is >= 0 and int sel && sel < activeSuggestions.Count ? sel : 0;
            var chosen = activeSuggestions[idx];
            inputView.Text = chosen.InsertText;
            inputView.MoveEnd();
            autocompletePopup.Visible = false;
            window.SetNeedsDraw();
            return true;
        }

        void CancelActiveTurn()
        {
            if (Volatile.Read(ref busy) == 0)
                return;

            transcriptView.AddSystemNotice("Cancelling active run...");
            try { activeTurnCts?.Cancel(); } catch { }
            _ = Task.Run(async () =>
            {
                if (_controller.Engine is not null)
                    await _controller.Engine.CancelActiveRunAsync("Cancelled via Esc in TUI", CancellationToken.None).ConfigureAwait(false);
            });
        }

        void RefreshSidebarData()
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var sessionsTask = _controller.Engine is not null
                        ? _controller.Engine.ListCoreSessionsAsync(cancellationToken: cancellationToken)
                        : Task.FromResult<IReadOnlyList<CoreSessionSummaryDto>>([]);
                    var agentsTask = _controller.ExternalAgents is not null
                        ? _controller.ExternalAgents.DiscoverAllAsync(cancellationToken)
                        : Task.FromResult<IReadOnlyList<ExternalAgentDescriptor>>([]);

                    await Task.WhenAll(sessionsTask, agentsTask).ConfigureAwait(false);
                    var fetchedSessions = sessionsTask.Result;
                    var fetchedAgents = agentsTask.Result;

                    app.Invoke(() =>
                    {
                        sessionEntries.Clear();
                        sessionEntries.AddRange(fetchedSessions.Take(12));
                        sessionDisplay.Clear();
                        sessionDisplay.Add("+ New Session");
                        foreach (var s in sessionEntries)
                        {
                            var active = string.Equals(s.Id, _controller.SessionId, StringComparison.OrdinalIgnoreCase) ? "● " : "  ";
                            var title = string.IsNullOrWhiteSpace(s.Title) ? s.Id[..Math.Min(8, s.Id.Length)] : s.Title;
                            sessionDisplay.Add($"{active}{TrimLabel(title, 24)}");
                        }

                        if (fetchedAgents.Count > 0)
                        {
                            agentDescriptors.Clear();
                            agentDescriptors.AddRange(fetchedAgents);
                            agentDisplay.Clear();
                            foreach (var label in BuildAgentLabels(agentDescriptors))
                                agentDisplay.Add(label);
                        }

                        RefreshModeAndWorkspaceLists();
                        RefreshHeaderAndActivity();
                    });
                }
                catch
                {
                    // Background refresh must never crash the TUI.
                }
            }, cancellationToken);
        }

        void RefreshModeAndWorkspaceLists()
        {
            modeDisplay.Clear();
            foreach (var m in BuildModeLabels())
                modeDisplay.Add(m);
            modesList.SelectedItem = (int)_controller.ActiveMode;

            workspaceDisplay.Clear();
            foreach (var w in BuildWorkspaceLabels())
                workspaceDisplay.Add(w);
        }

        void TriggerSend()
        {
            var text = (inputView.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(text))
                return;

            autocompletePopup.Visible = false;

            // Allow `/steer` and `/cancel` even while a run is actively streaming!
            if (Volatile.Read(ref busy) != 0)
            {
                if (text.Equals("/cancel", StringComparison.OrdinalIgnoreCase))
                {
                    inputView.Text = string.Empty;
                    CancelActiveTurn();
                    return;
                }
                if (text.StartsWith("/steer ", StringComparison.OrdinalIgnoreCase))
                {
                    var guidance = text[7..].Trim();
                    inputView.Text = string.Empty;
                    _history.Record(text);
                    transcriptView.AddSystemNotice($"Steering active run: {guidance}");
                    _ = Task.Run(async () =>
                    {
                        var ok = _controller.Engine is not null
                            && await _controller.Engine.SteerActiveRunAsync(guidance, cancellationToken).ConfigureAwait(false);
                        app.Invoke(() => transcriptView.AddSystemNotice(ok ? "Steering guidance delivered." : "No active Core run accepted steer.", !ok));
                    }, cancellationToken);
                    return;
                }
                transcriptView.AddSystemNotice("A run is already in progress. Press Esc to cancel or use `/steer <guidance>`.");
                return;
            }

            if (Interlocked.Exchange(ref busy, 1) != 0)
                return;

            inputView.Text = string.Empty;
            _history.Record(text);

            var isSlash = text.StartsWith('/');
            if (!isSlash)
                transcriptView.AddUserMessage(text, _controller.ActiveMode);
            else if (text.Equals("/clear", StringComparison.OrdinalIgnoreCase))
                transcriptView.ClearEntries();

            activeRunLabel = isSlash ? $"Executing {text.Split(' ')[0]}" : $"Running {_controller.ActiveMode}";
            runStopwatch = Stopwatch.StartNew();
            activeTurnCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            RefreshHeaderAndActivity();

            var turnCt = activeTurnCts.Token;
            _ = Task.Run(async () =>
            {
                var startedStreamBlock = false;
                try
                {
                    var reply = await _controller.HandleInputAsync(
                        text,
                        onStreamDelta: chunk =>
                        {
                            app.Invoke(() =>
                            {
                                if (!startedStreamBlock)
                                {
                                    startedStreamBlock = true;
                                    var backendLabel = _controller.Backend == ExecutionBackend.ProviderProxy ? "Proxy" : "TinadecCore";
                                    transcriptView.BeginAssistantStream(_controller.ActiveMode, backendLabel);
                                }
                                transcriptView.AppendStreamChunk(chunk);
                            });
                            return ValueTask.CompletedTask;
                        },
                        cancellationToken: turnCt).ConfigureAwait(false);

                    app.Invoke(() =>
                    {
                        if (startedStreamBlock)
                        {
                            transcriptView.EndAssistantStream();
                        }
                        else if (!string.IsNullOrEmpty(reply))
                        {
                            if (text.StartsWith("/resume", StringComparison.OrdinalIgnoreCase))
                                transcriptView.LoadFromHistory(_controller.Messages);
                            else
                                transcriptView.AddSystemNotice(reply);
                        }

                        RefreshModeAndWorkspaceLists();
                        if (_controller.ShouldExit)
                            app.RequestStop();
                    });

                    if (!isSlash || text.StartsWith("/new", StringComparison.OrdinalIgnoreCase) || text.StartsWith("/resume", StringComparison.OrdinalIgnoreCase))
                        RefreshSidebarData();
                }
                catch (OperationCanceledException)
                {
                    app.Invoke(() =>
                    {
                        if (startedStreamBlock) transcriptView.EndAssistantStream();
                        transcriptView.AddSystemNotice("Run cancelled.");
                    });
                }
                catch (Exception ex)
                {
                    app.Invoke(() =>
                    {
                        if (startedStreamBlock) transcriptView.EndAssistantStream();
                        transcriptView.AddSystemNotice(ex.Message, isError: true);
                    });
                }
                finally
                {
                    runStopwatch?.Stop();
                    activeTurnCts?.Dispose();
                    activeTurnCts = null;
                    Interlocked.Exchange(ref busy, 0);
                    app.Invoke(RefreshHeaderAndActivity);
                }
            }, CancellationToken.None);
        }

        // Composer ergonomic keybindings:
        //   Enter -> Send (or accept autocomplete)
        //   Shift+Enter / Alt+Enter -> Newline
        //   Tab -> Accept autocomplete
        //   Up / Down -> History navigation (when single line) or autocomplete list navigation
        //   Esc -> Close autocomplete OR cancel active run
        inputView.KeyDown += (_, key) =>
        {
            if (key == Key.Tab && autocompletePopup.Visible)
            {
                if (AcceptTopSuggestion())
                    key.Handled = true;
                return;
            }

            if (key == Key.Esc)
            {
                if (autocompletePopup.Visible)
                {
                    autocompletePopup.Visible = false;
                    window.SetNeedsDraw();
                    key.Handled = true;
                }
                else if (Volatile.Read(ref busy) != 0)
                {
                    CancelActiveTurn();
                    key.Handled = true;
                }
                return;
            }

            if (key == Key.Enter)
            {
                key.Handled = true;
                if (autocompletePopup.Visible && activeSuggestions.Count > 0)
                {
                    var idx = autocompleteList.SelectedItem is >= 0 and int s && s < activeSuggestions.Count ? s : 0;
                    var chosen = activeSuggestions[idx];
                    if (chosen.InsertText.EndsWith(' '))
                    {
                        AcceptTopSuggestion();
                        return;
                    }
                    AcceptTopSuggestion();
                }
                TriggerSend();
                return;
            }

            if (key == Key.Enter.WithShift || key == Key.Enter.WithAlt)
            {
                inputView.InsertText("\n");
                key.Handled = true;
                return;
            }

            if (key == Key.PageUp)
            {
                transcriptView.ScrollBy(-Math.Max(1, transcriptView.Viewport.Height - 2));
                key.Handled = true;
                return;
            }

            if (key == Key.PageDown)
            {
                transcriptView.ScrollBy(Math.Max(1, transcriptView.Viewport.Height - 2));
                key.Handled = true;
                return;
            }

            if (key == Key.CursorUp)
            {
                if (autocompletePopup.Visible && activeSuggestions.Count > 0)
                {
                    var cur = autocompleteList.SelectedItem ?? 0;
                    autocompleteList.SelectedItem = Math.Max(0, cur - 1);
                    key.Handled = true;
                    return;
                }

                var current = inputView.Text ?? string.Empty;
                if (!current.Contains('\n') && _history.TryNavigatePrevious(current, out var prev))
                {
                    inputView.Text = prev;
                    inputView.MoveEnd();
                    key.Handled = true;
                }
                return;
            }

            if (key == Key.CursorDown)
            {
                if (autocompletePopup.Visible && activeSuggestions.Count > 0)
                {
                    var cur = autocompleteList.SelectedItem ?? 0;
                    autocompleteList.SelectedItem = Math.Min(activeSuggestions.Count - 1, cur + 1);
                    key.Handled = true;
                    return;
                }

                var current = inputView.Text ?? string.Empty;
                if (!current.Contains('\n') && _history.TryNavigateNext(current, out var next))
                {
                    inputView.Text = next;
                    inputView.MoveEnd();
                    key.Handled = true;
                }
            }
        };

        inputView.ContentsChanged += (_, _) => UpdateAutocomplete();

        autocompleteList.Accepting += (_, args) =>
        {
            args.Handled = true;
            AcceptTopSuggestion();
            inputView.SetFocus();
        };

        // Sidebar interactions
        sessionsList.Accepting += (_, args) =>
        {
            args.Handled = true;
            var idx = sessionsList.SelectedItem;
            if (idx is null or < 0) return;
            if (idx.Value == 0)
            {
                inputView.Text = "/new";
                TriggerSend();
            }
            else if (idx.Value - 1 < sessionEntries.Count)
            {
                var target = sessionEntries[idx.Value - 1];
                inputView.Text = $"/resume {target.Id}";
                TriggerSend();
            }
            inputView.SetFocus();
        };

        workspacesList.Accepting += (_, args) =>
        {
            args.Handled = true;
            var idx = workspacesList.SelectedItem;
            if (idx is >= 0 && idx.Value < _controller.Projects.Count)
            {
                var proj = _controller.Projects[idx.Value];
                if (_controller.SelectProject(proj.ProjectId))
                {
                    transcriptView.AddSystemNotice($"Switched workspace to '{proj.Name}' ({proj.RootPath}).");
                    RefreshModeAndWorkspaceLists();
                    RefreshHeaderAndActivity();
                }
            }
            inputView.SetFocus();
        };

        modesList.Accepting += (_, args) =>
        {
            args.Handled = true;
            var idx = modesList.SelectedItem;
            if (idx is >= 0 && idx.Value < modeNames.Length && _controller.TrySelectMode(modeNames[idx.Value]))
            {
                transcriptView.AddSystemNotice($"Switched mode to {_controller.ActiveMode}.");
                RefreshModeAndWorkspaceLists();
                RefreshHeaderAndActivity();
            }
            inputView.SetFocus();
        };

        agentsList.Accepting += (_, args) =>
        {
            args.Handled = true;
            var idx = agentsList.SelectedItem;
            if (idx is >= 0 && idx.Value < agentDescriptors.Count)
            {
                inputView.Text = $"/agent {agentDescriptors[idx.Value].AgentId} ";
                inputView.SetFocus();
                inputView.MoveEnd();
            }
        };

        sendButton.Accepting += (_, args) =>
        {
            args.Handled = true;
            TriggerSend();
        };

        // Styled dark modal Gate Approval Dialog wired to TinadecCore approvals
        _controller.Engine?.SetApprovalHandler((approval, ct) =>
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            using var reg = ct.Register(() => tcs.TrySetResult(false));
            app.Invoke(() =>
            {
                var approved = ShowApprovalDialog(app, approval);
                transcriptView.AddSystemNotice(
                    $"Gate '{approval.Title}' ({approval.ApprovalId}) {(approved ? "approved" : "rejected")}.",
                    isError: !approved);
                tcs.TrySetResult(approved);
            });
            return tcs.Task;
        });

        var statusBar = new StatusBar(
        [
            new Shortcut(Key.Q.WithCtrl, "Detach", () => app.RequestStop()),
            new Shortcut(Key.F2, "Sidebar", ToggleSidebar),
            new Shortcut(Key.F3, "Fold Tools", () =>
            {
                transcriptView.ToggleCollapseToolCards();
                RefreshHeaderAndActivity();
            }),
            new Shortcut(Key.F5, "Refresh", RefreshSidebarData),
            new Shortcut(Key.Esc, "Cancel", CancelActiveTurn),
        ]);
        statusBar.SetScheme(TuiTheme.StatusBarScheme);

        window.Add(headerLabel, sidebarFrame, transcriptFrame, activityLabel, composerFrame, autocompletePopup, statusBar);

        return new WorkbenchHandle
        {
            Window = window,
            Transcript = transcriptView,
            ComposerInput = inputView,
            Sidebar = sidebarFrame,
            AutocompletePopup = autocompletePopup,
            HeaderLabel = headerLabel,
            ActivityLabel = activityLabel,
            TriggerSend = TriggerSend,
            ToggleSidebar = ToggleSidebar,
            RefreshSidebarAsync = RefreshSidebarData,
            UpdateAutocomplete = UpdateAutocomplete,
            AcceptTopSuggestion = AcceptTopSuggestion,
            DisposeResources = _ =>
            {
                if (spinnerToken is not null)
                    app.RemoveTimeout(spinnerToken);
                try { activeTurnCts?.Cancel(); } catch { }
                activeTurnCts?.Dispose();
                window.Dispose();
            },
        };
    }

    private static bool ShowApprovalDialog(IApplication app, CoreApprovalPrompt approval)
    {
        var approved = false;
        using var dialog = new Dialog
        {
            Title = $" ◆ Approval Required · {approval.Title} ",
            Width = Dim.Percent(70),
            Height = 14,
            BorderStyle = LineStyle.Rounded,
        };
        dialog.SetScheme(TuiTheme.PopupScheme);

        var summaryView = new TextView
        {
            X = 1,
            Y = 1,
            Width = Dim.Fill(1),
            Height = Dim.Fill(3),
            ReadOnly = true,
            WordWrap = true,
            Text = $"{approval.Summary}\n\nApproval ID : {approval.ApprovalId}\nRun ID      : {approval.RunId ?? "(current)"}",
        };
        summaryView.SetScheme(TuiTheme.CanvasScheme);

        var approveBtn = new Button { Text = " _Approve (Y) ", IsDefault = true };
        approveBtn.SetScheme(TuiTheme.ComposerScheme);
        approveBtn.Accepting += (_, e) =>
        {
            e.Handled = true;
            approved = true;
            app.RequestStop(dialog);
        };

        var rejectBtn = new Button { Text = " _Reject (N) " };
        rejectBtn.SetScheme(TuiTheme.PopupScheme);
        rejectBtn.Accepting += (_, e) =>
        {
            e.Handled = true;
            approved = false;
            app.RequestStop(dialog);
        };

        dialog.Add(summaryView);
        dialog.AddButton(approveBtn);
        dialog.AddButton(rejectBtn);
        app.Run(dialog);
        return approved;
    }

    private void SeedInitialTranscript(RichTranscriptView transcript)
    {
        if (_controller.Messages.Count > 0)
        {
            transcript.LoadFromHistory(_controller.Messages);
            return;
        }

        transcript.AddBanner(
            "TinadecTerminal · Detachable Native .NET 11 TUI",
            "Attached to always-on TinadecCore backend & Multica-grade local Agent bridge (Antigravity / Claude / Codex / OpenCode / Gemini / Cursor / Copilot / ACP).",
            "Press Ctrl+Q or /detach to leave background tasks running · Press F2 to toggle sidebar · Type / for commands.");
    }

    private string BuildHeaderText()
    {
        var proj = _controller.ActiveProject?.Name ?? "workspace";
        var backend = _controller.Backend == ExecutionBackend.ProviderProxy
            ? "Proxy:ZeroKey"
            : $"Core:{(_controller.Engine?.LastDiscoveredCoreUrl ?? "auto")}";
        var daemonState = _controller.DaemonManager is not null && _controller.DaemonManager.IsRunning(out var m) && m is not null
            ? $"● Daemon PID {m.Pid}"
            : "○ Standalone";
        var shortSid = _controller.SessionId.Length > 8 ? _controller.SessionId[..8] : _controller.SessionId;
        return $" ◆ TINADEC │ {proj} │ [{_controller.ActiveMode}] │ #{shortSid} │ {backend} │ {daemonState}";
    }

    private string BuildIdleActivityText(bool toolsCollapsed)
    {
        var foldState = toolsCollapsed ? "Tools: Folded [F3]" : "Tools: Expanded [F3]";
        return $" Ready · {_controller.ActiveMode} · Enter Send · Shift+Enter Newline · / Commands · {foldState} · Ctrl+Q Detach";
    }

    private IEnumerable<string> BuildModeLabels()
    {
        foreach (var mode in Enum.GetValues<WorkMode>())
        {
            var marker = mode == _controller.ActiveMode ? "● " : "  ";
            yield return $"{marker}{mode}";
        }
    }

    private IEnumerable<string> BuildWorkspaceLabels()
    {
        foreach (var p in _controller.Projects)
        {
            var marker = _controller.ActiveProject is not null && string.Equals(p.ProjectId, _controller.ActiveProject.ProjectId, StringComparison.OrdinalIgnoreCase)
                ? "● "
                : "  ";
            yield return $"{marker}{TrimLabel(p.Name, 24)}";
        }
    }

    private static IEnumerable<string> BuildAgentLabels(IEnumerable<ExternalAgentDescriptor> agents)
    {
        foreach (var a in agents)
        {
            var marker = a.Available ? "● " : "○ ";
            yield return $"{marker}{TrimLabel(a.AgentId, 24)}";
        }
    }

    private static string TrimLabel(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..(maxLen - 1)] + "…";
}
#endif
