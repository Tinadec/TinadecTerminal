#if TINADEC_FULL_PROFILE
using System.Text;
using Terminal.Gui.Drawing;
using Terminal.Gui.Input;
using Terminal.Gui.ViewBase;
using GuiAttribute = Terminal.Gui.Drawing.Attribute;

namespace TinadecTerminal.Full.Tui;

internal sealed record StyledSegment(string Text, GuiAttribute Attr);
internal sealed record RenderedLine(IReadOnlyList<StyledSegment> Segments, GuiAttribute BackgroundAttr);

internal enum TranscriptEntryKind
{
    Banner,
    User,
    Assistant,
    ToolCard,
    System,
    Error,
}

internal sealed class TranscriptEntry
{
    public TranscriptEntryKind Kind { get; init; }
    public string Header { get; init; } = string.Empty;
    public StringBuilder Content { get; } = new();
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.Now;
}

/// <summary>
/// High-performance virtual-scrolling rich transcript view for Terminal.Gui v2.6.0.
/// Renders Markdown (headings, bold, inline code, fenced code blocks, bullets), colored unified diffs
/// (+ emerald / - rose / @@ cyan), and collapsible tool/step cards without full-string TextView flicker.
/// </summary>
internal sealed class RichTranscriptView : View
{
    private readonly List<TranscriptEntry> _entries = [];
    private readonly List<RenderedLine> _lines = [];
    private TranscriptEntry? _streamingEntry;
    private int _lastWrapWidth = -1;
    private int _scrollTop;
    private bool _autoFollowBottom = true;
    private bool _collapseToolCards;

    public RichTranscriptView()
    {
        CanFocus = true;
        SetScheme(TuiTheme.CanvasScheme);
    }

    public bool CollapseToolCards => _collapseToolCards;
    public int EntryCount => _entries.Count;
    public int RenderedLineCount => _lines.Count;
    internal int ScrollTop => _scrollTop;
    internal bool AutoFollowBottom => _autoFollowBottom;

    public void ToggleCollapseToolCards()
    {
        _collapseToolCards = !_collapseToolCards;
        RebuildLines(force: true);
        SetNeedsDraw();
    }

    public void ClearEntries()
    {
        _entries.Clear();
        _streamingEntry = null;
        _lines.Clear();
        _scrollTop = 0;
        _autoFollowBottom = true;
        SetNeedsDraw();
    }

    public void AddBanner(string title, string subtitle, string hint)
    {
        var entry = new TranscriptEntry { Kind = TranscriptEntryKind.Banner, Header = title };
        entry.Content.AppendLine(subtitle);
        entry.Content.Append(hint);
        _entries.Add(entry);
        RebuildLines(force: true);
        SetNeedsDraw();
    }

    public void AddUserMessage(string prompt, WorkMode mode)
    {
        var entry = new TranscriptEntry
        {
            Kind = TranscriptEntryKind.User,
            Header = $"YOU · {mode} · {DateTime.Now:HH:mm:ss}",
        };
        entry.Content.Append(prompt);
        _entries.Add(entry);
        _streamingEntry = null;
        _autoFollowBottom = true;
        RebuildLines(force: true);
        SetNeedsDraw();
    }

    public void BeginAssistantStream(WorkMode mode, string backendLabel)
    {
        var entry = new TranscriptEntry
        {
            Kind = TranscriptEntryKind.Assistant,
            Header = $"TINADEC · {mode} · {backendLabel}",
        };
        _entries.Add(entry);
        _streamingEntry = entry;
        RebuildLines(force: true);
        SetNeedsDraw();
    }

    public void AppendStreamChunk(string chunk)
    {
        if (string.IsNullOrEmpty(chunk))
            return;

        if (_streamingEntry is null)
        {
            BeginAssistantStream(WorkMode.Solo, "TinadecCore");
        }

        _streamingEntry!.Content.Append(chunk);
        RebuildLines(force: true);
        SetNeedsDraw();
    }

    public void EndAssistantStream()
    {
        _streamingEntry = null;
        RebuildLines(force: true);
        SetNeedsDraw();
    }

    public void AddToolCard(string title, string detail)
    {
        var entry = new TranscriptEntry
        {
            Kind = TranscriptEntryKind.ToolCard,
            Header = title,
        };
        entry.Content.Append(detail);
        _entries.Add(entry);
        RebuildLines(force: true);
        SetNeedsDraw();
    }

    public void AddSystemNotice(string text, bool isError = false)
    {
        var entry = new TranscriptEntry
        {
            Kind = isError ? TranscriptEntryKind.Error : TranscriptEntryKind.System,
            Header = isError ? "ERROR" : "SYSTEM",
        };
        entry.Content.Append(text);
        _entries.Add(entry);
        RebuildLines(force: true);
        SetNeedsDraw();
    }

    public void LoadFromHistory(IReadOnlyList<TuiMessage> messages)
    {
        ClearEntries();
        foreach (var msg in messages)
        {
            if (msg.Role.Equals("user", StringComparison.OrdinalIgnoreCase))
                AddUserMessage(msg.Content, msg.Mode);
            else if (msg.Role.Equals("system", StringComparison.OrdinalIgnoreCase))
                AddSystemNotice(msg.Content);
            else
            {
                BeginAssistantStream(msg.Mode, msg.Backend == ExecutionBackend.ProviderProxy ? "Proxy" : "TinadecCore");
                AppendStreamChunk(msg.Content);
                EndAssistantStream();
            }
        }
    }

    public void ScrollToBottom()
    {
        _autoFollowBottom = true;
        ClampScroll();
        SetNeedsDraw();
    }

    public void ScrollBy(int deltaLines)
    {
        var maxScroll = Math.Max(0, _lines.Count - Math.Max(1, Viewport.Height));
        _scrollTop = Math.Clamp(_scrollTop + deltaLines, 0, maxScroll);
        _autoFollowBottom = _scrollTop >= maxScroll;
        SetNeedsDraw();
    }

    protected override bool OnKeyDown(Key key)
    {
        var page = Math.Max(1, Viewport.Height - 2);
        if (key == Key.CursorUp) { ScrollBy(-1); return true; }
        if (key == Key.CursorDown) { ScrollBy(1); return true; }
        if (key == Key.PageUp) { ScrollBy(-page); return true; }
        if (key == Key.PageDown) { ScrollBy(page); return true; }
        if (key == Key.Home) { _scrollTop = 0; _autoFollowBottom = false; SetNeedsDraw(); return true; }
        if (key == Key.End) { ScrollToBottom(); return true; }
        return base.OnKeyDown(key);
    }

    protected override bool OnMouseEvent(Mouse mouse)
    {
        if (mouse.Flags.HasFlag(MouseFlags.WheeledUp))
        {
            ScrollBy(-3);
            return true;
        }
        if (mouse.Flags.HasFlag(MouseFlags.WheeledDown))
        {
            ScrollBy(3);
            return true;
        }
        return base.OnMouseEvent(mouse);
    }

    protected override bool OnDrawingContent(DrawContext? context)
    {
        var width = Viewport.Width;
        var height = Viewport.Height;
        if (width <= 0 || height <= 0)
            return true;

        var targetWrapWidth = ComputeWrapWidth(width);
        if (_lastWrapWidth != targetWrapWidth)
            RebuildLinesForWidth(targetWrapWidth);

        ClampScroll();

        for (var row = 0; row < height; row++)
        {
            var lineIdx = _scrollTop + row;
            Move(0, row);

            if (lineIdx < 0 || lineIdx >= _lines.Count)
            {
                SetAttribute(TuiTheme.BodyAttr);
                AddStr(new string(' ', width));
                continue;
            }

            var line = _lines[lineIdx];
            var col = 0;
            foreach (var seg in line.Segments)
            {
                if (col >= width) break;
                SetAttribute(seg.Attr);
                var text = seg.Text;
                var remaining = width - col;
                var toDraw = TruncateToCells(text, remaining, out var drawnCells);
                AddStr(toDraw);
                col += drawnCells;
            }

            if (col < width)
            {
                SetAttribute(line.BackgroundAttr);
                AddStr(new string(' ', width - col));
            }
        }

        // Draw subtle right-edge scrollbar thumb when content overflows
        if (_lines.Count > height && width >= 4)
        {
            var thumbHeight = Math.Max(1, height * height / _lines.Count);
            var maxScroll = Math.Max(1, _lines.Count - height);
            var thumbTop = (int)Math.Round((double)_scrollTop / maxScroll * Math.Max(0, height - thumbHeight));
            for (var r = 0; r < height; r++)
            {
                Move(width - 1, r);
                var isThumb = r >= thumbTop && r < thumbTop + thumbHeight;
                SetAttribute(isThumb ? TuiTheme.SubHeadingAttr : TuiTheme.RuleAttr);
                AddStr(isThumb ? "█" : "│");
            }
        }

        return true;
    }

    internal IReadOnlyList<string> GetPlainTextLinesForTests(int width = 80)
    {
        RebuildLinesForWidth(width);
        return _lines.Select(l => string.Concat(l.Segments.Select(s => s.Text))).ToArray();
    }

    private void ClampScroll()
    {
        var height = Math.Max(1, Viewport.Height);
        var maxScroll = Math.Max(0, _lines.Count - height);
        if (_autoFollowBottom)
            _scrollTop = maxScroll;
        else
            _scrollTop = Math.Clamp(_scrollTop, 0, maxScroll);
    }

    private static int ComputeWrapWidth(int viewportWidth) =>
        Math.Max(20, viewportWidth > 4 ? viewportWidth - 1 : 80);

    private void RebuildLines(bool force)
    {
        var width = ComputeWrapWidth(Viewport.Width);
        if (!force && _lastWrapWidth == width)
            return;
        RebuildLinesForWidth(width);
    }

    private void RebuildLinesForWidth(int width)
    {
        _lastWrapWidth = Math.Max(20, width);
        _lines.Clear();

        foreach (var entry in _entries)
        {
            RenderEntry(entry, _lastWrapWidth);
        }

        ClampScroll();
    }

    private void RenderEntry(TranscriptEntry entry, int width)
    {
        var bodyWidth = Math.Max(12, width - 3);
        switch (entry.Kind)
        {
            case TranscriptEntryKind.Banner:
            {
                _lines.Add(new RenderedLine([new StyledSegment($" ◆ {entry.Header}", TuiTheme.HeadingAttr)], TuiTheme.BodyAttr));
                foreach (var raw in SplitNormalizedLines(entry.Content.ToString()))
                {
                    foreach (var wrapped in WrapPlain(raw, bodyWidth))
                        _lines.Add(new RenderedLine([new StyledSegment($"   {wrapped}", TuiTheme.MutedAttr)], TuiTheme.BodyAttr));
                }
                _lines.Add(new RenderedLine([new StyledSegment(" " + new string('─', Math.Max(10, width - 2)), TuiTheme.RuleAttr)], TuiTheme.BodyAttr));
                break;
            }

            case TranscriptEntryKind.User:
            {
                _lines.Add(new RenderedLine([], TuiTheme.BodyAttr));
                _lines.Add(new RenderedLine([new StyledSegment($" ▸ {entry.Header}", TuiTheme.UserBadgeAttr)], TuiTheme.BodyAttr));
                foreach (var raw in SplitNormalizedLines(entry.Content.ToString()))
                {
                    foreach (var wrapped in WrapPlain(raw, bodyWidth))
                        _lines.Add(new RenderedLine([new StyledSegment(" │ ", TuiTheme.UserBadgeAttr), new StyledSegment(wrapped, TuiTheme.BodyAttr)], TuiTheme.BodyAttr));
                }
                break;
            }

            case TranscriptEntryKind.ToolCard:
            {
                var indicator = _collapseToolCards ? "▸" : "▾";
                _lines.Add(new RenderedLine([new StyledSegment($" {indicator} [TOOL] {entry.Header}", TuiTheme.ToolHeaderAttr)], TuiTheme.ToolHeaderAttr));
                if (!_collapseToolCards)
                {
                    var rawLines = SplitNormalizedLines(entry.Content.ToString());
                    var cap = Math.Min(rawLines.Length, 14);
                    for (var i = 0; i < cap; i++)
                    {
                        foreach (var wrapped in WrapPlain(rawLines[i], bodyWidth))
                            _lines.Add(new RenderedLine([new StyledSegment($"   {wrapped}", TuiTheme.ToolBodyAttr)], TuiTheme.ToolBodyAttr));
                    }
                    if (rawLines.Length > cap)
                        _lines.Add(new RenderedLine([new StyledSegment($"   … (+{rawLines.Length - cap} lines, F3 to fold)", TuiTheme.MutedAttr)], TuiTheme.ToolBodyAttr));
                }
                break;
            }

            case TranscriptEntryKind.System:
            case TranscriptEntryKind.Error:
            {
                var attr = entry.Kind == TranscriptEntryKind.Error ? TuiTheme.ErrorAttr : TuiTheme.SystemAttr;
                var prefix = entry.Kind == TranscriptEntryKind.Error ? " ✖ " : " · ";
                foreach (var raw in SplitNormalizedLines(entry.Content.ToString()))
                {
                    foreach (var wrapped in WrapPlain(raw, bodyWidth))
                        _lines.Add(new RenderedLine([new StyledSegment(prefix + wrapped, attr)], TuiTheme.BodyAttr));
                }
                break;
            }

            case TranscriptEntryKind.Assistant:
            {
                _lines.Add(new RenderedLine([], TuiTheme.BodyAttr));
                _lines.Add(new RenderedLine([new StyledSegment($" ◆ {entry.Header}", TuiTheme.AssistantBadgeAttr)], TuiTheme.BodyAttr));
                RenderRichMarkdownAndDiff(entry.Content.ToString(), bodyWidth);
                break;
            }
        }
    }

    private void RenderRichMarkdownAndDiff(string markdown, int bodyWidth)
    {
        var rawLines = SplitNormalizedLines(markdown);
        var inCodeFence = false;
        var inDiffFence = false;

        foreach (var raw in rawLines)
        {
            var trimmed = raw.TrimStart();

            // Fenced code blocks ```lang
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (!inCodeFence)
                {
                    inCodeFence = true;
                    var lang = trimmed[3..].Trim();
                    inDiffFence = lang.Equals("diff", StringComparison.OrdinalIgnoreCase);
                    var label = string.IsNullOrEmpty(lang) ? "code" : lang;
                    _lines.Add(new RenderedLine([new StyledSegment($"   ┌─ {label} ", TuiTheme.CodeFenceAttr)], TuiTheme.CodeLineAttr));
                }
                else
                {
                    inCodeFence = false;
                    inDiffFence = false;
                    _lines.Add(new RenderedLine([new StyledSegment("   └─", TuiTheme.CodeFenceAttr)], TuiTheme.CodeLineAttr));
                }
                continue;
            }

            // Inside fenced block (or auto-detected unified diff lines)
            if (inCodeFence)
            {
                var lineAttr = inDiffFence ? ClassifyDiffAttribute(raw, TuiTheme.CodeLineAttr) : TuiTheme.CodeLineAttr;
                foreach (var wrapped in WrapPlain(raw, bodyWidth - 2))
                    _lines.Add(new RenderedLine([new StyledSegment("   │ ", TuiTheme.CodeFenceAttr), new StyledSegment(wrapped, lineAttr)], lineAttr));
                continue;
            }

            // Inline tool/step trace emitted by Core SSE (`[tool...] ...` or `[step...] ...`)
            if ((trimmed.StartsWith("[tool", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("[step", StringComparison.OrdinalIgnoreCase))
                && trimmed.Contains(']'))
            {
                if (_collapseToolCards)
                {
                    var closeIdx = trimmed.IndexOf(']');
                    var badge = trimmed[..(closeIdx + 1)];
                    _lines.Add(new RenderedLine([new StyledSegment($"   ▸ {badge} (folded — press F3)", TuiTheme.ToolHeaderAttr)], TuiTheme.ToolHeaderAttr));
                }
                else
                {
                    foreach (var wrapped in WrapPlain(trimmed, bodyWidth))
                        _lines.Add(new RenderedLine([new StyledSegment($"   {wrapped}", TuiTheme.ToolBodyAttr)], TuiTheme.ToolBodyAttr));
                }
                continue;
            }

            // Auto-detected unified diff lines outside fences
            if (IsUnifiedDiffLine(raw))
            {
                var diffAttr = ClassifyDiffAttribute(raw, TuiTheme.BodyAttr);
                foreach (var wrapped in WrapPlain(raw, bodyWidth))
                    _lines.Add(new RenderedLine([new StyledSegment($"   {wrapped}", diffAttr)], diffAttr));
                continue;
            }

            // Markdown headings
            if (trimmed.StartsWith("### ", StringComparison.Ordinal))
            {
                foreach (var wrapped in WrapPlain(trimmed[4..], bodyWidth))
                    _lines.Add(new RenderedLine([new StyledSegment($"   {wrapped}", TuiTheme.SubHeadingAttr)], TuiTheme.BodyAttr));
                continue;
            }
            if (trimmed.StartsWith("## ", StringComparison.Ordinal) || trimmed.StartsWith("# ", StringComparison.Ordinal))
            {
                var heading = trimmed.TrimStart('#', ' ');
                foreach (var wrapped in WrapPlain(heading, bodyWidth))
                    _lines.Add(new RenderedLine([new StyledSegment($"   {wrapped}", TuiTheme.HeadingAttr)], TuiTheme.BodyAttr));
                continue;
            }

            // Markdown horizontal rule
            if (trimmed is "---" or "***" or "___")
            {
                _lines.Add(new RenderedLine([new StyledSegment("   " + new string('─', Math.Max(8, bodyWidth - 2)), TuiTheme.RuleAttr)], TuiTheme.BodyAttr));
                continue;
            }

            // Bullet list normalization
            var displayLine = raw;
            if (trimmed.StartsWith("- ", StringComparison.Ordinal) || trimmed.StartsWith("* ", StringComparison.Ordinal))
            {
                var indentLen = raw.Length - trimmed.Length;
                displayLine = new string(' ', indentLen) + "• " + trimmed[2..];
            }

            foreach (var wrapped in WrapPlain(displayLine, bodyWidth))
            {
                var segs = new List<StyledSegment> { new("   ", TuiTheme.BodyAttr) };
                segs.AddRange(ParseInlineMarkdown(wrapped));
                _lines.Add(new RenderedLine(segs, TuiTheme.BodyAttr));
            }
        }
    }

    private static bool IsUnifiedDiffLine(string raw) =>
        raw.StartsWith("--- a/", StringComparison.Ordinal)
        || raw.StartsWith("+++ b/", StringComparison.Ordinal)
        || raw.StartsWith("@@ ", StringComparison.Ordinal)
        || (raw.Length > 1 && raw[0] == '+' && raw[1] != '+')
        || (raw.Length > 1 && raw[0] == '-' && raw[1] != '-' && raw[1] != ' ');

    private static GuiAttribute ClassifyDiffAttribute(string raw, GuiAttribute fallback)
    {
        if (raw.StartsWith("--- ", StringComparison.Ordinal) || raw.StartsWith("+++ ", StringComparison.Ordinal))
            return TuiTheme.DiffHeaderAttr;
        if (raw.StartsWith("@@ ", StringComparison.Ordinal))
            return TuiTheme.DiffHunkAttr;
        if (raw.StartsWith('+') && !raw.StartsWith("+++", StringComparison.Ordinal))
            return TuiTheme.DiffAddAttr;
        if (raw.StartsWith('-') && !raw.StartsWith("---", StringComparison.Ordinal))
            return TuiTheme.DiffDelAttr;
        return fallback;
    }

    private static List<StyledSegment> ParseInlineMarkdown(string line)
    {
        var result = new List<StyledSegment>();
        var i = 0;
        var plainStart = 0;

        void FlushPlain(int end)
        {
            if (end > plainStart)
                result.Add(new StyledSegment(line[plainStart..end], TuiTheme.BodyAttr));
        }

        while (i < line.Length)
        {
            // Inline code `...`
            if (line[i] == '`')
            {
                var close = line.IndexOf('`', i + 1);
                if (close > i + 1)
                {
                    FlushPlain(i);
                    result.Add(new StyledSegment($" {line[(i + 1)..close]} ", TuiTheme.InlineCodeAttr));
                    i = close + 1;
                    plainStart = i;
                    continue;
                }
            }

            // Bold **...**
            if (i + 1 < line.Length && line[i] == '*' && line[i + 1] == '*')
            {
                var close = line.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (close > i + 2)
                {
                    FlushPlain(i);
                    result.Add(new StyledSegment(line[(i + 2)..close], TuiTheme.BoldAttr));
                    i = close + 2;
                    plainStart = i;
                    continue;
                }
            }

            i++;
        }

        FlushPlain(line.Length);
        return result;
    }

    private static string[] SplitNormalizedLines(string text) =>
        text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');

    private static List<string> WrapPlain(string text, int maxCells)
    {
        if (maxCells <= 4 || string.IsNullOrEmpty(text))
            return [text];

        var lines = new List<string>();
        var sb = new StringBuilder();
        var cells = 0;

        foreach (var rune in text.EnumerateRunes())
        {
            var w = EstimateRuneWidth(rune);
            if (cells + w > maxCells && sb.Length > 0)
            {
                lines.Add(sb.ToString());
                sb.Clear();
                cells = 0;
            }
            sb.Append(rune.ToString());
            cells += w;
        }

        lines.Add(sb.ToString());
        return lines;
    }

    private static string TruncateToCells(string text, int maxCells, out int drawnCells)
    {
        drawnCells = 0;
        if (maxCells <= 0 || string.IsNullOrEmpty(text))
            return string.Empty;

        var sb = new StringBuilder(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            var w = EstimateRuneWidth(rune);
            if (drawnCells + w > maxCells)
                break;
            sb.Append(rune.ToString());
            drawnCells += w;
        }
        return sb.ToString();
    }

    private static int EstimateRuneWidth(Rune rune)
    {
        var v = rune.Value;
        if (v < 0x20) return 0;
        // CJK Unified Ideographs, Fullwidth forms, Hangul, Hiragana/Katakana, CJK punctuation
        if ((v >= 0x1100 && v <= 0x115F)
            || (v >= 0x2E80 && v <= 0xA4CF)
            || (v >= 0xAC00 && v <= 0xD7A3)
            || (v >= 0xF900 && v <= 0xFAFF)
            || (v >= 0xFE10 && v <= 0xFE6F)
            || (v >= 0xFF00 && v <= 0xFF60)
            || (v >= 0xFFE0 && v <= 0xFFE6)
            || (v >= 0x1F300 && v <= 0x1FAFF))
        {
            return 2;
        }
        return 1;
    }
}
#endif
