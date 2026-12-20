#if TINADEC_FULL_PROFILE
namespace TinadecTerminal.Full.Tui;

/// <summary>
/// Up/Down prompt history navigator with draft preservation (like modern terminal REPLs / Codex / Claude Code).
/// </summary>
public sealed class TuiPromptHistory
{
    public const int MaxEntries = 200;

    private readonly List<string> _entries = [];
    private int _cursor = -1; // -1 means editing fresh draft
    private string _savedDraft = string.Empty;

    public int Count => _entries.Count;

    public void Record(string prompt)
    {
        var trimmed = prompt?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return;

        if (_entries.Count == 0 || !string.Equals(_entries[^1], trimmed, StringComparison.Ordinal))
        {
            _entries.Add(trimmed);
            if (_entries.Count > MaxEntries)
                _entries.RemoveAt(0);
        }

        ResetNavigation();
    }

    public void ResetNavigation()
    {
        _cursor = -1;
        _savedDraft = string.Empty;
    }

    public bool TryNavigatePrevious(string currentText, out string replacement)
    {
        if (_entries.Count == 0)
        {
            replacement = currentText;
            return false;
        }

        if (_cursor == -1)
        {
            _savedDraft = currentText;
            _cursor = _entries.Count - 1;
        }
        else if (_cursor > 0)
        {
            _cursor--;
        }

        replacement = _entries[_cursor];
        return true;
    }

    public bool TryNavigateNext(string currentText, out string replacement)
    {
        if (_cursor == -1)
        {
            replacement = currentText;
            return false;
        }

        if (_cursor < _entries.Count - 1)
        {
            _cursor++;
            replacement = _entries[_cursor];
            return true;
        }

        _cursor = -1;
        replacement = _savedDraft;
        _savedDraft = string.Empty;
        return true;
    }
}
#endif
