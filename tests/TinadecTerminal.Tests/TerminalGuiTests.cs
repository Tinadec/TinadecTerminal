using System.Net;
using System.Text;
using Terminal.Gui.App;
using Terminal.Gui.Drivers;
using TinadecTerminal.Cli;
using TinadecTerminal.ExternalAgents;
using TinadecTerminal.Full;
using TinadecTerminal.Full.Tui;
using TinadecTerminal.Tools;

namespace TinadecTerminal.Tests;

public sealed class TerminalGuiTests
{
    [Fact]
    public void TuiPromptHistory_NavigatesDeduplicatesAndPreservesDraft()
    {
        var history = new TuiPromptHistory();
        history.Record("first prompt");
        history.Record("first prompt"); // consecutive duplicate ignored
        history.Record("second prompt");
        Assert.Equal(2, history.Count);

        // Press Up while typing an unsent draft
        Assert.True(history.TryNavigatePrevious("unsent draft", out var p1));
        Assert.Equal("second prompt", p1);

        Assert.True(history.TryNavigatePrevious(p1, out var p2));
        Assert.Equal("first prompt", p2);

        // Clamps at oldest
        Assert.True(history.TryNavigatePrevious(p2, out var p3));
        Assert.Equal("first prompt", p3);

        // Navigate back down restores second prompt, then unsent draft
        Assert.True(history.TryNavigateNext(p3, out var n1));
        Assert.Equal("second prompt", n1);

        Assert.True(history.TryNavigateNext(n1, out var n2));
        Assert.Equal("unsent draft", n2);

        // Already at newest
        Assert.False(history.TryNavigateNext(n2, out _));
    }

    [Fact]
    public void TuiCommandCatalog_MatchesSlashCommandsAndDynamicSubArguments()
    {
        var catalog = new TuiCommandCatalog();
        var projects = new[] { "TinadecTerminal", "TinadecCore" };
        var agents = new[] { "antigravity", "claude-code", "codex" };

        var allSlash = catalog.Match("/", projects, agents);
        Assert.True(allSlash.Count >= 6);
        Assert.Contains(allSlash, s => s.DisplayLabel == "/mode");
        Assert.Contains(allSlash, s => s.DisplayLabel == "/steer");

        var modeMatch = catalog.Match("/mode p", projects, agents);
        Assert.Single(modeMatch);
        Assert.Equal("/mode Plan", modeMatch[0].InsertText);

        var agentMatch = catalog.Match("/agent an", projects, agents);
        Assert.Single(agentMatch);
        Assert.Equal("/agent antigravity ", agentMatch[0].InsertText);

        var projMatch = catalog.Match("/project Core", projects, agents);
        Assert.Single(projMatch);
        Assert.Equal("/project TinadecCore", projMatch[0].InsertText);

        var backendMatch = catalog.Match("/backend p", projects, agents);
        Assert.Single(backendMatch);
        Assert.Equal("/backend proxy", backendMatch[0].InsertText);

        var resumeMatch = catalog.Match("/resume l", projects, agents);
        Assert.Single(resumeMatch);
        Assert.Equal("/resume last", resumeMatch[0].InsertText);
    }

    [Fact]
    public void RichTranscriptView_RendersMarkdownDiffToolFoldingCjkAndVirtualScroll()
    {
        using var view = new RichTranscriptView();
        view.AddBanner("Tinadec", "Ready", "Hint");
        view.AddUserMessage("请检查一下 `App.cs` 的修改", WorkMode.Review);
        view.AddToolCard("file_read App.cs", "line 1\nline 2\nline 3");
        view.BeginAssistantStream(WorkMode.Review, "TinadecCore");
        view.AppendStreamChunk(
            "# Summary\n" +
            "- Fixed **zero-flicker** rendering with `RichTranscriptView`\n" +
            "[tool:shell] dotnet test passed\n" +
            "```diff\n" +
            "--- a/App.cs\n" +
            "+++ b/App.cs\n" +
            "@@ -1,2 +1,2 @@\n" +
            "-oldLine();\n" +
            "+newLine();\n" +
            "```\n" +
            "中文长段落测试：这是一段包含多个全角汉字的文本用于验证双宽度字符换行是否正确。");
        view.EndAssistantStream();

        var expandedLines = view.GetPlainTextLinesForTests(width: 48);
        var joinedExpanded = string.Join('\n', expandedLines);
        Assert.Contains("Summary", joinedExpanded);
        Assert.Contains("• Fixed zero-flicker rendering", joinedExpanded);
        Assert.Contains("┌─ diff", joinedExpanded);
        Assert.Contains("+newLine();", joinedExpanded);
        Assert.Contains("line 2", joinedExpanded);
        Assert.Contains("[tool:shell] dotnet test passed", joinedExpanded);

        // CJK line wrapped into multiple lines at narrow width
        Assert.True(expandedLines.Count(l => l.Contains('中') || l.Contains('双') || l.Contains('正')) >= 2);

        // F3 fold collapses both dedicated ToolCard entries and inline [tool:...] traces
        Assert.False(view.CollapseToolCards);
        view.ToggleCollapseToolCards();
        Assert.True(view.CollapseToolCards);

        var foldedLines = view.GetPlainTextLinesForTests(width: 48);
        var joinedFolded = string.Join('\n', foldedLines);
        Assert.True(foldedLines.Count < expandedLines.Count);
        Assert.DoesNotContain("line 2", joinedFolded);
        Assert.Contains("folded — press F3", joinedFolded);

        // Scrolling up pauses auto-follow; ScrollToBottom re-enables it
        view.ScrollBy(-5);
        Assert.False(view.AutoFollowBottom);
        view.ScrollToBottom();
        Assert.True(view.AutoFollowBottom);
    }

    private sealed class SequencedHttpHandler(Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : null;
            lock (Requests)
                Requests.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            return await handler(request, body, cancellationToken).ConfigureAwait(false);
        }
    }

    [Fact]
    public async Task TuiStateController_SteerAndCancel_DispatchRunControlRequestsToCore()
    {
        var streamStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var handler = new SequencedHttpHandler(async (req, _, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/api/v1/health")
                return JsonResp("""{"status":"ok"}""");
            if (path == "/api/v1/agent-modes")
                return JsonResp("[]");
            if (path == "/api/v1/projects")
                return JsonResp("""{"id":"11111111-1111-1111-1111-111111111111"}""");
            if (path == "/api/v1/sessions")
                return JsonResp("""{"id":"44444444-4444-4444-4444-444444444444","title":"TUI"}""");
            if (path.EndsWith("/interactions", StringComparison.Ordinal))
                return JsonResp("""{"interaction_id":"i1","turn_id":"t1","run_id":"run_live_42","status":"running"}""");
            if (path == "/api/v1/runs/run_live_42/control")
                return JsonResp("""{"ok":true}""");
            if (path == "/api/v1/runs/run_live_42/stream")
            {
                streamStarted.TrySetResult();
                await releaseStream.Task.WaitAsync(ct).ConfigureAwait(false);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("data: {\"kind\":\"answer.delta\",\"delta\":\"Steered output\"}\ndata: {\"kind\":\"run.completed\",\"finish_reason\":\"stop\"}\n", Encoding.UTF8, "text/event-stream"),
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var tempDir = Path.Combine(Path.GetTempPath(), "tinadec_runctl_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using var http = new HttpClient(handler);
            var engine = new HeadlessCoreEngine(
                SandboxedToolHost.CreateDefault(),
                options: new HeadlessCoreOptions { CoreUrlOverride = "http://127.0.0.1:49998" },
                httpClient: http,
                envReader: _ => null);

            var controller = new TuiStateController(
                [new ProjectEntry("p1", "TinadecTerminal", tempDir)],
                engine,
                ExecutionBackend.LocalCore);

            var runTask = controller.HandleInputAsync("Refactor TUI");
            await streamStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.Equal("run_live_42", engine.ActiveRunId);

            var steerReply = await controller.HandleInputAsync("/steer Focus on unit tests");
            Assert.Contains("Steering guidance delivered", steerReply);

            var cancelReply = await controller.HandleInputAsync("/cancel");
            Assert.Contains("Cancellation signal sent", cancelReply);

            releaseStream.TrySetResult();
            var finalOutput = await runTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains("Steered output", finalOutput);
            Assert.Null(engine.ActiveRunId);

            lock (handler.Requests)
            {
                Assert.Contains(handler.Requests, r =>
                    r.Path == "/api/v1/runs/run_live_42/control"
                    && r.Body is not null
                    && r.Body.Contains("\"action\":\"steer\"", StringComparison.Ordinal)
                    && r.Body.Contains("Focus on unit tests", StringComparison.Ordinal));
                Assert.Contains(handler.Requests, r =>
                    r.Path == "/api/v1/runs/run_live_42/control"
                    && r.Body is not null
                    && r.Body.Contains("\"action\":\"cancel\"", StringComparison.Ordinal));
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void TerminalGuiApp_MountsDrawsTogglesSidebarAndAutocompletesOnHeadlessAnsiDriver()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "tinadec_gui_driver_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var engine = new HeadlessCoreEngine(
                SandboxedToolHost.CreateDefault(),
                options: new HeadlessCoreOptions { DisableCoreDiscovery = true },
                envReader: _ => null);
            var controller = new TuiStateController(
                [new ProjectEntry("p1", "TinadecTerminal", tempDir)],
                engine,
                ExecutionBackend.LocalCore,
                ExternalAgentRegistry.CreateDefault(),
                new DaemonManager(tempDir));

            var guiApp = new TerminalGuiApp(controller);

            using IApplication app = Application.Create();
            app.Init(DriverRegistry.Names.ANSI);
            using var wb = guiApp.BuildWorkbench(app, CancellationToken.None);

            var token = app.Begin(wb.Window);
            Assert.NotNull(token);
            try
            {
                app.LayoutAndDraw();

                Assert.Contains("TINADEC", wb.HeaderLabel.Text);
                Assert.Contains("TinadecTerminal", wb.HeaderLabel.Text);
                Assert.True(wb.Sidebar.Visible);
                Assert.True(wb.Transcript.EntryCount >= 1);

                // Toggle sidebar off & back on
                wb.ToggleSidebar();
                Assert.False(wb.Sidebar.Visible);
                app.LayoutAndDraw();

                wb.ToggleSidebar();
                Assert.True(wb.Sidebar.Visible);
                app.LayoutAndDraw();

                // Slash-command autocomplete popup & Tab/Enter acceptance
                wb.ComposerInput.Text = "/mo";
                wb.UpdateAutocomplete();
                Assert.True(wb.AutocompletePopup.Visible);
                app.LayoutAndDraw();

                Assert.True(wb.AcceptTopSuggestion());
                Assert.Equal("/mode ", wb.ComposerInput.Text);
                Assert.False(wb.AutocompletePopup.Visible);

                // Rich transcript draw with Markdown, Diff, and folded tool card
                wb.Transcript.AddToolCard("shell", "echo ok");
                wb.Transcript.BeginAssistantStream(WorkMode.Solo, "TinadecCore");
                wb.Transcript.AppendStreamChunk("## Done\n```diff\n-a\n+b\n```");
                wb.Transcript.EndAssistantStream();
                wb.Transcript.ToggleCollapseToolCards();
                app.LayoutAndDraw();
            }
            finally
            {
                app.End(token);
            }
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    private static HttpResponseMessage JsonResp(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
