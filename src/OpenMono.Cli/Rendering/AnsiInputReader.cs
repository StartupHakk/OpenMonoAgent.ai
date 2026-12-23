using System.Diagnostics;
using System.Text;
using OpenMono.Commands;
using OpenMono.Config;
using OpenMono.Permissions;
using OpenMono.Playbooks;
using OpenMono.Session;
using OpenMono.Utils;

namespace OpenMono.Rendering;

internal sealed class AnsiInputReader(
    AnsiPainter           painter,
    AnsiSuggestionOverlay suggestions,
    ITerminal             terminal) : IInputReader
{

    private readonly StringBuilder _bgInputBuf = new();
    // Guards _bgInputBuf: the BgInput thread mutates it while the PaintLoop thread
    // samples it via BgInputText. Unlocked concurrent Append/ToString is what made
    // the input box visibly "blip" with torn partial text.
    private readonly object _bgInputLock = new();
    private volatile bool _bgInputActive;
    private Thread? _bgInputThread;

    private readonly List<string> _inputHistory = [];
    private int _historyIndex = -1;

    private DateTime _lastCtrlCTime = DateTime.MinValue;

    // >0 while a wizard holds a BeginCancellablePrompts scope: a single Ctrl+C at
    // any prompt then cancels the prompt (PromptCancelledException) and does NOT
    // touch _lastCtrlCTime, so the next Ctrl+C at the main input is a fresh first press.
    private int _cancelScopes;
    private bool CtrlCCancelsPrompt => Volatile.Read(ref _cancelScopes) > 0;

    public IDisposable BeginCancellablePrompts()
    {
        Interlocked.Increment(ref _cancelScopes);
        return new PromptCancelScope(() => Interlocked.Decrement(ref _cancelScopes));
    }

    // Images stashed by a binary-clipboard paste (Ctrl+V with an image in the
    // clipboard). Drained by the caller after ReadInput() via GetPendingImageParts().
    // The input thread adds; the main thread drains — both sides take the lock.
    private readonly List<ImagePart> _pendingImageParts = [];
    private readonly object _pendingImagePartsLock = new();

    // Set by TryReadEscapeSequence when a left click lands on the status-bar HOST
    // chip; cleared at the start of every escape read, so only the caller that
    // parsed the click can act on it (the main input runs it, a busy turn toasts).
    private string? _clickCommand;

    private (int scroll, string? paste, int wordMove, int lineMove) TryReadEscapeSequence()
    {
        _clickCommand = null;
        var seq = new StringBuilder(32);
        while (seq.Length < 64)
        {
            var waited = 0;
            while (!Console.KeyAvailable && waited < 10) { Thread.Sleep(1); waited++; }
            if (!Console.KeyAvailable) break;
            var k = terminal.TryReadKey();
            if (k is null) break;
            var ch = k.Value.KeyChar;
            seq.Append(ch);
            var s = seq.ToString();

            if (s == "[200~")
                return (0, ReadBracketedPasteContent(), 0, 0);

            if ((ch >= 'A' && ch <= 'Z') || (ch >= 'a' && ch <= 'z') || ch == '~')
            {
                if (s == "O" && Console.KeyAvailable)
                    continue;

                if ((ch == 'M' || ch == 'm') && s.Length > 3 && s[0] == '[' && s[1] == '<')
                {
                    var body  = s.Substring(2, s.Length - 3);
                    var parts = body.Split(';');
                    if (parts.Length >= 3 &&
                        int.TryParse(parts[0], out var cb) &&
                        int.TryParse(parts[1], out var cx) &&
                        int.TryParse(parts[2], out var cy))
                    {
                        if ((cb & 0x40) != 0)
                        {
                            var dir = cb & 0x3;
                            if (dir == 0) return (+2, null, 0, 0);
                            if (dir == 1) return (-2, null, 0, 0);
                            return (0, null, 0, 0);
                        }

                        if (ch == 'M' && (cb & 0x60) == 0 && (cb & 0x03) == 0
                            && painter.HostChipCommandAt(cx, cy) is { } chipCommand)
                        {
                            _clickCommand = chipCommand;
                            return (0, null, 0, 0);
                        }

                        var screenRow = cy - 1;
                        var screenCol = cx - 2;
                        if (ch == 'M' && (cb & 0x20) == 0 && (cb & 0x03) == 0)
                            painter.MouseSelectStart(screenRow, screenCol);
                        else if (ch == 'M' && (cb & 0x20) != 0)
                            painter.MouseSelectExtend(screenRow, screenCol);
                        else if (ch == 'm')
                        {
                            var sel = painter.MouseSelectCommit();
                            if (!string.IsNullOrEmpty(sel))
                            {
                                CopyToClipboard(sel);
                                var n = sel.Length;
                                painter.ShowToast($"Copied {n} character{(n == 1 ? "" : "s")} to clipboard");
                            }
                        }
                    }
                    return (0, null, 0, 0);
                }

                return s switch
                {
                    "b" or "[1;3D" or "[1;5D" => (0, null, -1,  0),
                    "f" or "[1;3C" or "[1;5C" => (0, null, +1,  0),
                    "[1;9D" or "[H" or "OH"   => (0, null,  0, -1),
                    "[1;9C" or "[F" or "OF"   => (0, null,  0, +1),
                    "[5~"                      => (+1, null,  0,  0),
                    "[6~"                      => (-1, null,  0,  0),
                    "[1;2A"                    => (+2, null,  0,  0),
                    "[1;2B"                    => (-2, null,  0,  0),
                    _                          => (0, null,  0,  0),
                };
            }
        }
        return (0, null, 0, 0);
    }

    private void ApplyScroll(int scroll)
    {
        switch (scroll)
        {
            case  1: painter.ScrollPageUp();   break;
            case -1: painter.ScrollPageDown(); break;
            case  2: painter.ScrollBy(+3);     break;
            case -2: painter.ScrollBy(-3);     break;
            default: return;
        }
        painter.Paint();
    }

    private static int MoveWordBackward(string text, int cursor)
    {
        var pos = cursor;
        while (pos > 0 && text[pos - 1] == ' ') pos--;
        while (pos > 0 && text[pos - 1] != ' ') pos--;
        return pos;
    }

    private static int MoveWordForward(string text, int cursor)
    {
        var pos = cursor;
        while (pos < text.Length && text[pos] != ' ') pos++;
        while (pos < text.Length && text[pos] == ' ') pos++;
        return pos;
    }

    private string ReadBracketedPasteContent()
    {
        var sb = new StringBuilder(1024);
        const string end = "\x1b[201~";
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var waited = 0;
            while (!Console.KeyAvailable && waited < 200) { Thread.Sleep(1); waited++; }
            if (!Console.KeyAvailable) break;
            var k = terminal.TryReadKey();
            if (k is null) break;

            var ch = k.Value.Key == ConsoleKey.Escape ? '\x1b'
                   : k.Value.Key == ConsoleKey.Enter  ? '\n'
                   : k.Value.KeyChar;
            if (ch == '\0') continue;

            sb.Append(ch);

            if (ch == '~' && sb.Length >= end.Length &&
                sb.ToString(sb.Length - end.Length, end.Length) == end)
            {
                sb.Remove(sb.Length - end.Length, end.Length);
                break;
            }
        }
        return sb.ToString();
    }

    internal Action OnSafeExit { private get; set; } = () => { };

    internal CancellationTokenSource? CurrentTurnCts { get; set; }

    // Lets Program.cs intercept a subset of slash commands (those flagged
    // ICommand.SafeDuringActiveTurn) typed while a turn is active, and run them as a
    // side channel instead of splicing the raw text into the live turn's conversation
    // history as if it were a plain follow-up message. Returns true if it handled the
    // text (caller must not also enqueue it as a plain message); false to fall through
    // to the existing queueing behavior unchanged.
    internal Func<string, bool>? TryDispatchDuringTurn { private get; set; }

    private Func<string>? _liveMainInput;
    internal string BgInputText
    {
        get
        {
            var live = _liveMainInput;
            if (live is not null) return live();
            lock (_bgInputLock) return _bgInputBuf.ToString();
        }
    }
    internal bool IsBackgroundInputActive => _bgInputActive;

    private string SnapshotBgInput()
    {
        lock (_bgInputLock) return _bgInputBuf.ToString();
    }

    internal void StartBackgroundInput(string? preserveText = null)
    {
        StopBackgroundInput();
        if (preserveText is not null)
        {
            lock (_bgInputLock)
            {
                _bgInputBuf.Clear();
                _bgInputBuf.Append(preserveText);
            }
        }
        _bgInputActive = true;
        var displayText = BgInputText;
        painter.DrawInputText(displayText, displayText.Length);
        painter.Write($"{AnsiPainter.E}[?25h");
        painter.Write($"{AnsiPainter.E}[?2004h");
        AnsiPainter.Flush();
        Console.TreatControlCAsInput = true;
        _bgInputThread = new Thread(BgInputLoop) { IsBackground = true, Name = "BgInput" };
        _bgInputThread.Start();
    }

    internal void StopBackgroundInput()
    {
        _bgInputActive = false;
        var thread = _bgInputThread;
        _bgInputThread = null;
        if (thread is not null && thread != Thread.CurrentThread && thread.IsAlive)
            thread.Join(TimeSpan.FromMilliseconds(500));
        painter.Write($"{AnsiPainter.E}[?2004l");
        AnsiPainter.Flush();
    }

    private void BgInputLoop()
    {
        var sugVis = false;

        while (_bgInputActive)
        {
            // Drain every key already sitting in the console buffer before sleeping.
            // Sleeping after a single key let fast-typed bursts lag behind Enter —
            // the leftover keys then surfaced at the *next* prompt (split message).
            while (_bgInputActive)
            {
                var result = terminal.TryReadKey();
                if (result is null) break;
                var k = result.Value;
                if (!_bgInputActive) return;

                if (k.Key == ConsoleKey.Escape)
                {
                    if (!Console.KeyAvailable) { var ms = 0; while (!Console.KeyAvailable && ms < 50) { Thread.Sleep(1); ms++; } }
                    if (Console.KeyAvailable)
                    {
                        var (scroll, paste, _, _) = TryReadEscapeSequence();
                        if (paste is not null)
                        {
                            if (sugVis) { suggestions.HideSuggestions(SnapshotBgInput()); sugVis = false; }
                            string ps;
                            lock (_bgInputLock)
                            {
                                _bgInputBuf.Append(paste.Replace("\r\n", "\n").Replace('\r', '\n'));
                                ps = _bgInputBuf.ToString();
                            }
                            painter.DrawInputText(ps, ps.Length);
                        }
                        else if (scroll != 0) { ApplyScroll(scroll); }
                        else if (_clickCommand is not null)
                        {
                            _clickCommand = null;
                            painter.ShowToast("Host can be switched when this response finishes — click HOST again then.");
                        }
                        continue;
                    }
                    if (sugVis) { suggestions.HideSuggestions(SnapshotBgInput()); sugVis = false; continue; }
                    CurrentTurnCts?.Cancel();
                    continue;
                }

                if (k.Key == ConsoleKey.PageUp)   { painter.ScrollPageUp(); painter.Paint(); continue; }
                if (k.Key == ConsoleKey.PageDown) { painter.ScrollPageDown(); painter.Paint(); continue; }

                if (k.Key == ConsoleKey.C && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    var now = DateTime.UtcNow;
                    var isDouble = (now - _lastCtrlCTime).TotalSeconds <= 1.5;
                    _lastCtrlCTime = now;

                    if (isDouble)
                    {
                        _bgInputActive = false;
                        ProcessWatchdog.ScheduleHardKill();
                        OnSafeExit();
                        Environment.Exit(0);
                    }
                    else
                    {
                        if (sugVis) { suggestions.HideSuggestions(SnapshotBgInput()); sugVis = false; }
                        CurrentTurnCts?.Cancel();
                        painter.ShowCtrlCBanner();
                    }
                    continue;
                }

                if (k.Key == ConsoleKey.U && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    if (sugVis) { suggestions.HideSuggestions(SnapshotBgInput()); sugVis = false; }
                    lock (_bgInputLock) _bgInputBuf.Clear();
                    painter.DrawInputText("", 0);
                    continue;
                }

                if (k.Key == ConsoleKey.W && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    string? ws = null;
                    lock (_bgInputLock)
                    {
                        if (_bgInputBuf.Length > 0)
                        {
                            var s   = _bgInputBuf.ToString();
                            var end = s.Length;
                            while (end > 0 && s[end - 1] == ' ') end--;
                            while (end > 0 && s[end - 1] != ' ') end--;
                            _bgInputBuf.Clear();
                            _bgInputBuf.Append(s[..end]);
                            ws = _bgInputBuf.ToString();
                        }
                    }
                    if (ws is not null)
                    {
                        suggestions.UpdateSuggestions(ws, ref sugVis);
                        painter.DrawInputText(ws, ws.Length);
                    }
                    continue;
                }

                if (k.Key == ConsoleKey.Home && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                { painter.ScrollToTop(); painter.Paint(); continue; }

                if (k.Key == ConsoleKey.End && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                { painter.ScrollToBottom(); painter.Paint(); continue; }

                if (k.Key == ConsoleKey.UpArrow && sugVis && suggestions.FilteredCommands.Count > 0)
                { suggestions.MoveSuggestionSelection(-1); suggestions.DrawSuggestions(SnapshotBgInput()); continue; }
                if (k.Key == ConsoleKey.DownArrow && sugVis && suggestions.FilteredCommands.Count > 0)
                { suggestions.MoveSuggestionSelection(+1); suggestions.DrawSuggestions(SnapshotBgInput()); continue; }

                if (k.Key == ConsoleKey.Tab && sugVis && suggestions.FilteredCommands.Count > 0)
                {
                    var idx  = suggestions.SuggestionIndex >= 0 ? suggestions.SuggestionIndex : 0;
                    var comp = suggestions.FilteredCommands[idx].Name;
                    lock (_bgInputLock)
                    {
                        _bgInputBuf.Clear();
                        _bgInputBuf.Append(comp);
                    }
                    suggestions.HideSuggestions(comp);
                    sugVis = false;
                    painter.DrawInputText(comp, comp.Length);
                    continue;
                }

                if (k.Key == ConsoleKey.Enter)
                {
                    string text;
                    lock (_bgInputLock) text = _bgInputBuf.ToString().Trim();

                    if (sugVis && suggestions.SuggestionIndex >= 0 &&
                        suggestions.FilteredCommands.Count > 0 &&
                        suggestions.SuggestionIndex < suggestions.FilteredCommands.Count)
                    {
                        text = suggestions.FilteredCommands[suggestions.SuggestionIndex].Name;
                        lock (_bgInputLock)
                        {
                            _bgInputBuf.Clear();
                            _bgInputBuf.Append(text);
                        }
                    }
                    suggestions.HideSuggestions(SnapshotBgInput());
                    sugVis = false;

                    if (text is "exit" or "quit" or "q" or "/quit" or "/exit" or "/q")
                    {
                        CurrentTurnCts?.Cancel();
                        lock (_bgInputLock) _bgInputBuf.Clear();
                        painter.DrawInputText("", 0);
                        continue;
                    }
                    if (text.Length > 0 && !(TryDispatchDuringTurn?.Invoke(text) ?? false))
                        painter.EnqueueUserMessage(text);
                    lock (_bgInputLock) _bgInputBuf.Clear();
                    painter.DrawInputText("", 0);
                    continue;
                }

                if (k.Key == ConsoleKey.Backspace)
                {
                    string? bs = null;
                    lock (_bgInputLock)
                    {
                        if (_bgInputBuf.Length > 0)
                        {
                            _bgInputBuf.Remove(_bgInputBuf.Length - 1, 1);
                            bs = _bgInputBuf.ToString();
                        }
                    }
                    if (bs is not null)
                    {
                        suggestions.UpdateSuggestions(bs, ref sugVis);
                        painter.DrawInputText(bs, bs.Length);
                    }
                    continue;
                }

                if (k.Key == ConsoleKey.V && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    if (PasteImage())
                    {
                        continue;
                    }
                    var p = ReadClipboard();
                    if (p is not null)
                    {
                        if (sugVis) { suggestions.HideSuggestions(SnapshotBgInput()); sugVis = false; }
                        string ps;
                        lock (_bgInputLock)
                        {
                            _bgInputBuf.Append(p.Replace("\r\n", "\n").Replace('\r', '\n'));
                            ps = _bgInputBuf.ToString();
                        }
                        painter.DrawInputText(ps, ps.Length);
                    }
                    continue;
                }

                if (k.Modifiers.HasFlag(ConsoleModifiers.Alt))
                    continue;

                if (k.KeyChar != '\0' && !char.IsControl(k.KeyChar))
                {
                    string cs;
                    lock (_bgInputLock)
                    {
                        _bgInputBuf.Append(k.KeyChar);
                        cs = _bgInputBuf.ToString();
                    }
                    suggestions.UpdateSuggestions(cs, ref sugVis);
                    painter.DrawInputText(cs, cs.Length);
                }
            }

            if (_bgInputActive) Thread.Sleep(20);
        }
    }

    public void EnableCommandSuggestions(CommandRegistry registry)
        => suggestions.SetCommands(registry);

    public string ReadInput() => ReadInputCore(interactive: false);

    public string? ShowCommandPicker(CommandRegistry registry) => null;

    public Task<string> AskUserAsync(string question, CancellationToken ct)
    {
        var saved = SnapshotBgInput();
        painter.AddMessage(new AnsiPainter.Msg("sys", $"? {question}"));
        StopBackgroundInput();

        // The question lives in the lane (registered as a lane overlay so the paint
        // thread suppresses the normal input box while it is up, and redraws it on
        // every full repaint). ReadInputCore draws the answer in the same lane.
        string ans;
        try
        {
            painter.SetActionLane(question);
            painter.PaintConvThrottled(force: true);
            ans = ReadInputCore(interactive: true);
        }
        finally
        {
            painter.ClearActionLane();
            painter.Paint();
            StartBackgroundInput(saved);
        }
        painter.AddMessage(new AnsiPainter.Msg("user", ans));
        painter.Paint();
        return Task.FromResult(ans);
    }

    /// <summary>
    /// Masked secret prompt that stays inside the full-screen TUI chat lane.
    /// Echoes <c>*</c> only, never writes the value to the transcript,
    /// history, suggestions, or background buffer. Returns chars owned by
    /// the caller (hand to <c>HostIdentity</c> or zero them).
    /// </summary>
    public bool Interactive => true;

    public Task<char[]?> AskSecretAsync(string question, CancellationToken ct)
    {
        var saved = SnapshotBgInput();
        painter.AddMessage(new AnsiPainter.Msg("sys", $"? {question}"));
        StopBackgroundInput();

        char[]? secret;
        try
        {
            painter.SetActionLane(question,
                $"  {AnsiPainter.Fk}Secret input — masked, Enter confirm · Esc cancel{AnsiPainter.R}");
            painter.PaintConvThrottled(force: true);
            secret = ReadSecretCore(ct);
        }
        finally
        {
            painter.ClearActionLane();
            painter.Paint();
            StartBackgroundInput(saved);
        }
        if (secret is null)
            painter.AddMessage(new AnsiPainter.Msg("sys", "• hidden input cancelled"));
        else if (secret.Length > 0)
            painter.AddMessage(new AnsiPainter.Msg("sys", "• hidden input provided (not shown)"));
        else
            painter.AddMessage(new AnsiPainter.Msg("sys", "• empty input submitted"));
        painter.Paint();
        return Task.FromResult(secret);
    }

    private char[]? ReadSecretCore(CancellationToken ct)
    {
        painter.Sz();
        painter.Write($"{AnsiPainter.E}[?25h");
        painter.Write($"{AnsiPainter.E}[?2004h");

        var buf = new List<char>(64);
        var cur = 0;
        // The paint thread reads this for the context gauge — stars only,
        // never the secret itself.
        _liveMainInput = () => new string('*', buf.Count);

        void Draw() => painter.DrawInputText(new string('*', buf.Count), cur);
        Draw();
        AnsiPainter.Flush();

        var prev = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var result = terminal.TryReadKey();
                if (result is null)
                {
                    Thread.Sleep(20);
                    continue;
                }
                var k = result.Value;

                if (k.Key == ConsoleKey.PageUp) { painter.ScrollPageUp(); painter.Paint(); continue; }
                if (k.Key == ConsoleKey.PageDown) { painter.ScrollPageDown(); painter.Paint(); continue; }

                if (k.Key == ConsoleKey.C && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    if (CtrlCCancelsPrompt)
                    {
                        for (var i = 0; i < buf.Count; i++) buf[i] = '\0';
                        buf.Clear();
                        throw new PromptCancelledException();
                    }
                    var now = DateTime.UtcNow;
                    var isDouble = (now - _lastCtrlCTime).TotalSeconds <= 1.5;
                    if (isDouble)
                    {
                        ProcessWatchdog.ScheduleHardKill();
                        OnSafeExit();
                        Environment.Exit(0);
                    }
                    _lastCtrlCTime = now;
                    buf.Clear(); cur = 0;
                    Draw();
                    continue;
                }

                if (k.Key == ConsoleKey.Escape)
                {
                    if (!Console.KeyAvailable) { var ms = 0; while (!Console.KeyAvailable && ms < 50) { Thread.Sleep(1); ms++; } }
                    if (Console.KeyAvailable)
                    {
                        var (scroll, paste, _, _) = TryReadEscapeSequence();
                        if (paste is not null)
                        {
                            var c = paste.Replace("\r\n", "\n").Replace('\r', '\n');
                            foreach (var ch in c)
                            {
                                if (ch == '\n' || ch == '\r') continue;
                                buf.Insert(cur++, ch);
                            }
                            Draw();
                        }
                        else if (scroll != 0) { ApplyScroll(scroll); }
                        continue;
                    }
                    // Esc alone = cancel. Wipe what was typed. Distinct from
                    // an empty Enter (empty array) — the elevation flow counts
                    // an empty submit as an attempt but a cancel ends it.
                    for (var i = 0; i < buf.Count; i++) buf[i] = '\0';
                    buf.Clear();
                    return null;
                }

                if (k.Key == ConsoleKey.Enter)
                {
                    var secret = buf.ToArray();
                    for (var i = 0; i < buf.Count; i++) buf[i] = '\0';
                    buf.Clear();
                    painter.Write($"{AnsiPainter.E}[?25l{AnsiPainter.R}");
                    AnsiPainter.Flush();
                    return secret;
                }

                if (k.Key == ConsoleKey.Backspace)
                {
                    if (cur > 0) { buf.RemoveAt(cur - 1); cur--; Draw(); }
                    continue;
                }

                if (k.Key == ConsoleKey.Delete)
                {
                    if (cur < buf.Count) { buf.RemoveAt(cur); Draw(); }
                    continue;
                }

                if (k.Key == ConsoleKey.LeftArrow) { if (cur > 0) cur--; Draw(); continue; }
                if (k.Key == ConsoleKey.RightArrow) { if (cur < buf.Count) cur++; Draw(); continue; }
                if (k.Key == ConsoleKey.Home) { cur = 0; Draw(); continue; }
                if (k.Key == ConsoleKey.End) { cur = buf.Count; Draw(); continue; }

                if (k.Key == ConsoleKey.U && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    for (var i = 0; i < buf.Count; i++) buf[i] = '\0';
                    buf.Clear(); cur = 0;
                    Draw();
                    continue;
                }

                if ((k.Key == ConsoleKey.V && k.Modifiers.HasFlag(ConsoleModifiers.Control)) ||
                    (k.Key == ConsoleKey.Insert && k.Modifiers.HasFlag(ConsoleModifiers.Shift)))
                {
                    var p = ReadClipboard();
                    if (p is not null)
                    {
                        foreach (var ch in p.Replace("\r\n", "\n").Replace('\r', '\n'))
                        {
                            if (ch == '\n' || ch == '\r') continue;
                            buf.Insert(cur++, ch);
                        }
                        Draw();
                    }
                    continue;
                }

                if (k.KeyChar != '\0' && !char.IsControl(k.KeyChar))
                {
                    buf.Insert(cur++, k.KeyChar);
                    Draw();
                }
            }
        }
        finally
        {
            _liveMainInput = null;
            Console.TreatControlCAsInput = prev;
            painter.Write($"{AnsiPainter.E}[?2004l");
            AnsiPainter.Flush();
        }
    }

    public Task<string> AskUserAsync(string question, IReadOnlyList<string>? options, CancellationToken ct)
    {
        if (options is not { Count: > 0 })
            return AskUserAsync(question, ct);

        if (options.Count > 6)
        {
            var numbered = string.Join("\n", options.Select((o, i) => $"  [{i + 1}] {o}"));
            return AskUserAsync($"{question}\n{numbered}", ct);
        }

        var saved = _bgInputBuf.ToString();
        painter.AddMessage(new AnsiPainter.Msg("sys", $"? {question}"));
        StopBackgroundInput();
        Utils.DesktopNotifier.Alert("OpenMono — input needed", "The agent is waiting for your answer.");
        painter.PaintConvThrottled(force: true);

        string ans;
        try { ans = ReadChoiceOrText(question, options); }
        finally { painter.ClearLane(); }

        painter.AddMessage(new AnsiPainter.Msg("user", ans));
        painter.Paint();
        StartBackgroundInput(saved);
        return Task.FromResult(ans);
    }

    private string ReadChoiceOrText(string question, IReadOnlyList<string> options)
    {
        var custom = options.Count;
        var count = options.Count + 1;
        var selected = 0;
        var typed = new StringBuilder();
        bool OnCustom() => selected == custom;

        void Repaint() => painter.PaintChoiceMenu(question, options, selected, typed.ToString(), OnCustom());
        Repaint();

        var prev = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;
        try
        {
            while (true)
            {
                var result = terminal.TryReadKey();
                if (result is null) { Thread.Sleep(20); continue; }
                var k = result.Value;

                if (k.Key == ConsoleKey.Enter)
                {
                    if (OnCustom())
                    {
                        var text = typed.ToString().Trim();
                        if (text.Length == 0) continue;
                        return text;
                    }
                    return options[selected];
                }

                if (k.Key is ConsoleKey.UpArrow or ConsoleKey.LeftArrow)
                {
                    selected = (selected - 1 + count) % count;
                    Repaint();
                    continue;
                }
                if (k.Key is ConsoleKey.DownArrow or ConsoleKey.RightArrow or ConsoleKey.Tab)
                {
                    selected = (selected + 1) % count;
                    Repaint();
                    continue;
                }
                if (k.Key == ConsoleKey.Backspace)
                {
                    if (OnCustom() && typed.Length > 0) typed.Remove(typed.Length - 1, 1);
                    Repaint();
                    continue;
                }
                if (k.Key == ConsoleKey.Escape)
                {
                    if (!Console.KeyAvailable) { var ms = 0; while (!Console.KeyAvailable && ms < 50) { Thread.Sleep(1); ms++; } }
                    if (Console.KeyAvailable) TryReadEscapeSequence();
                    continue;
                }
                if (k.Key == ConsoleKey.C && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    if (CtrlCCancelsPrompt) throw new PromptCancelledException();
                    ProcessWatchdog.ScheduleHardKill();
                    OnSafeExit();
                    Environment.Exit(0);
                }
                if (OnCustom() && !char.IsControl(k.KeyChar))
                {
                    typed.Append(k.KeyChar);
                    Repaint();
                }
            }
        }
        finally { Console.TreatControlCAsInput = prev; }
    }

    public Task<PermissionResponse> AskPermissionAsync(string tool, string summary, CancellationToken ct)
    {
        var saved = SnapshotBgInput();
        StopBackgroundInput();

        // Alert the user in case the terminal/window isn't focused. Inside the
        // container this rings the host terminal bell; on the host it raises a
        // native OS notification.
        Utils.DesktopNotifier.Alert(
            "OpenMono — permission needed",
            $"The agent needs your permission to run {tool}.");

        painter.AddMessage(new AnsiPainter.Msg("sys",
            $"{AnsiPainter.Fy}▶ Permission: {tool}{AnsiPainter.R}\n{summary}"));
        painter.PaintConvThrottled(force: true);

        var title       = $"{AnsiPainter.Fy}{AnsiPainter.B}▸ Permission required: {tool}{AnsiPainter.R}  {AnsiPainter.Fk}↑/↓ move · Enter confirm{AnsiPainter.R}";
        var summaryLine = $"{AnsiPainter.Fw}{summary}{AnsiPainter.R}";

        PermissionResponse response;
        try { response = ReadPermissionMenu(title, summaryLine); }
        finally { painter.ClearLane(); }
        painter.Paint();
        StartBackgroundInput(saved);
        return Task.FromResult(response);
    }

    /// <summary>
    /// Elevated (sudo) host-execution consent card. Deliberately distinct from
    /// the normal permission card — red banner + double warning — so root
    /// escalation can never be mistaken for an ordinary tool approval. Any
    /// allow here is followed by the masked password prompt (the caller runs
    /// the attempt loop), which is the actual elevation consent.
    /// </summary>
    public Task<PermissionResponse> AskElevatedPermissionAsync(
        string tool, string summary, string command, CancellationToken ct)
    {
        var saved = SnapshotBgInput();
        StopBackgroundInput();

        Utils.DesktopNotifier.Alert(
            "OpenMono — ELEVATED permission needed",
            $"The agent needs root (sudo) on the host to run: {command}");

        painter.AddMessage(new AnsiPainter.Msg("sys",
            $"{AnsiPainter.Fr}{AnsiPainter.B}⚠ ELEVATED host execution — runs as root (sudo){AnsiPainter.R}\n" +
            $"{AnsiPainter.Fr}{command}{AnsiPainter.R}\n" +
            $"{AnsiPainter.Fk}Approving asks for your sudo password; nothing runs without it.{AnsiPainter.R}"));
        painter.PaintConvThrottled(force: true);

        var title = $"{AnsiPainter.Fr}{AnsiPainter.B}⚠ ELEVATED permission required: {tool} (sudo){AnsiPainter.R}  {AnsiPainter.Fk}↑/↓ move · Enter confirm{AnsiPainter.R}";
        var summaryLine = $"{AnsiPainter.Fr}{summary}{AnsiPainter.R}";

        PermissionResponse response;
        try { response = ReadPermissionMenu(title, summaryLine); }
        finally { painter.ClearLane(); }
        painter.Paint();
        StartBackgroundInput(saved);
        return Task.FromResult(response);
    }

    public Task<bool> RequestPlaybookApprovalAsync(PlaybookToolPlan plan, CancellationToken ct)
    {
        var saved = SnapshotBgInput();
        StopBackgroundInput();

        var stepsStr = string.Join(", ", plan.Steps.Select(s => s.Id));
        var toolsStr = string.Join(", ", plan.Tools.Select(t => t.Name));

        // Full plan in the transcript (it wraps); the lane below shows the
        // same text wrapped to fit, never cut with "...".
        painter.AddMessage(new AnsiPainter.Msg("sys",
            $"{AnsiPainter.Fy}▶ Playbook approval: {plan.PlaybookName}{AnsiPainter.R}\nSteps: {stepsStr}\nTools: {toolsStr}"));

        painter.Sz();
        var wrapW = Math.Max(1, painter.ComputeLayout("").MainW - 2);
        var summaryLines = AnsiPainter.Wrap($"Steps: {stepsStr}\nTools: {toolsStr}", wrapW);

        painter.PaintPermissionLane(
            $"{AnsiPainter.Fy}{AnsiPainter.B}▸ Approve playbook: {plan.PlaybookName}{AnsiPainter.R}",
            summaryLines,
            $"  {AnsiPainter.B}{AnsiPainter.Fg}[y]{AnsiPainter.R}{AnsiPainter.BgInput}  Allow",
            $"  {AnsiPainter.B}{AnsiPainter.Fy}[n]{AnsiPainter.R}{AnsiPainter.BgInput}  Deny",
            "",
            ""
        );

        bool approved;
        try
        {
            while (true)
            {
                var result = terminal.TryReadKey();
                if (result is null) { Thread.Sleep(20); continue; }
                var k = result.Value;

                if (k.KeyChar is 'y' or 'Y') { approved = true; break; }
                if (k.KeyChar is 'n' or 'N') { approved = false; break; }
            }
        }
        finally { painter.ClearLane(); }

        painter.Paint();
        StartBackgroundInput(saved);
        return Task.FromResult(approved);
    }

    private string ReadInputCore(bool interactive)
    {
        if (!interactive)
        {
            var queued = painter.DequeueMessage();
            if (queued is not null) return queued;
        }

        // Single-reader discipline: ReadInputCore owns the console here. Any overlay
        // (model picker, AskUser, permission menu) leaves a background key-reader
        // running on exit (StartBackgroundInput) — if that thread is still alive
        // when the main loop re-enters ReadInputCore, BOTH readers steal keystrokes
        // and each draws its own buffer into the input lane: the "two boxes on top
        // of each other, one character in each" garbling. Stop it before reading.
        StopBackgroundInput();

        painter.Sz();
        painter.Write($"{AnsiPainter.E}[?25h");
        painter.Write($"{AnsiPainter.E}[?2004h");

        var buf = new StringBuilder();
        lock (_bgInputLock)
        {
            if (_bgInputBuf.Length > 0)
            {
                buf.Append(_bgInputBuf);
                _bgInputBuf.Clear();
            }
        }
        var cur = buf.Length;
        _liveMainInput = () => buf.ToString();

        painter.DrawInputText(buf.ToString(), cur);
        AnsiPainter.Flush();

        var sugVis          = false;
        var atVis           = false;
        var ctrlCBannerShown = false;

        var prev = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;
        try
        {
            while (true)
            {
                var result = terminal.TryReadKey();
                if (result is null)
                {
                    // While idle, a queued message (typed ahead, or injected by the
                    // reminder scheduler) ends the wait the same way Enter would —
                    // but only on an empty line, so a half-typed message is never
                    // stolen mid-edit.
                    if (!interactive && buf.Length == 0 && painter.QueuedCount > 0)
                    {
                        var injected = painter.DequeueMessage();
                        if (injected is not null)
                        {
                            suggestions.HideSuggestions(""); sugVis = false; atVis = false;
                            painter.Write($"{AnsiPainter.E}[?25l{AnsiPainter.R}");
                            AnsiPainter.Flush();
                            return injected;
                        }
                    }
                    Thread.Sleep(20);
                    continue;
                }
                var k = result.Value;

                if (ctrlCBannerShown)
                {
                    ctrlCBannerShown = false;
                    painter.InvalidateFrameBuffer();
                    painter.PaintConvThrottled(force: true);
                }

                if (k.Key == ConsoleKey.PageUp)   { painter.ScrollPageUp(); painter.Paint(); continue; }
                if (k.Key == ConsoleKey.PageDown) { painter.ScrollPageDown(); painter.Paint(); continue; }

                if (k.Key == ConsoleKey.C && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    if (interactive && CtrlCCancelsPrompt)
                    {
                        suggestions.HideSuggestions(""); sugVis = false;
                        throw new PromptCancelledException();
                    }
                    var now = DateTime.UtcNow;
                    var isDouble = (now - _lastCtrlCTime).TotalSeconds <= 1.5;

                    if (isDouble)
                    {
                        suggestions.HideSuggestions(buf.ToString());
                        ProcessWatchdog.ScheduleHardKill();
                        OnSafeExit();
                        Environment.Exit(0);
                    }

                    _lastCtrlCTime = now;
                    buf.Clear(); cur = 0;
                    suggestions.HideSuggestions(""); sugVis = false;
                    painter.DrawInputText("", 0);
                    painter.ShowCtrlCBanner(); ctrlCBannerShown = true;
                    continue;
                }

                if ((k.Key == ConsoleKey.V && k.Modifiers.HasFlag(ConsoleModifiers.Control)) ||
                    (k.Key == ConsoleKey.Insert && k.Modifiers.HasFlag(ConsoleModifiers.Shift)))
                {
                    if (PasteImage())
                        continue;
                    var p = ReadClipboard();
                    if (p is not null)
                    {
                        var c = p.Replace("\r\n", "\n").Replace('\r', '\n');
                        buf.Insert(cur, c); cur += c.Length;
                        var ps = buf.ToString();
                        suggestions.UpdateSuggestions(ps, ref sugVis);
                        if (!sugVis) suggestions.UpdateAtSearch(ps, cur, ref atVis);
                        painter.DrawInputText(ps, cur);
                    }
                    continue;
                }

                if (k.Key == ConsoleKey.P && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    if (atVis) { suggestions.HideAtSuggestions(buf.ToString()); atVis = false; }
                    buf.Clear(); buf.Append('/'); cur = 1;
                    suggestions.UpdateSuggestions("/", ref sugVis);
                    painter.DrawInputText("/", 1);
                    continue;
                }

                if (k.Key == ConsoleKey.Escape)
                {
                    if (!Console.KeyAvailable) { var ms = 0; while (!Console.KeyAvailable && ms < 50) { Thread.Sleep(1); ms++; } }
                    if (Console.KeyAvailable)
                    {
                        var (scroll, paste, wordMove, lineMove) = TryReadEscapeSequence();
                        if (paste is not null)
                        {
                            var c = paste.Replace("\r\n", "\n").Replace('\r', '\n');
                            buf.Insert(cur, c); cur += c.Length;
                            var ps = buf.ToString();
                            suggestions.UpdateSuggestions(ps, ref sugVis);
                            if (!sugVis) suggestions.UpdateAtSearch(ps, cur, ref atVis);
                            painter.DrawInputText(ps, cur);
                        }
                        else if (wordMove < 0) { cur = MoveWordBackward(buf.ToString(), cur); painter.DrawInputText(buf.ToString(), cur); }
                        else if (wordMove > 0) { cur = MoveWordForward(buf.ToString(), cur);  painter.DrawInputText(buf.ToString(), cur); }
                        else if (lineMove < 0) { cur = 0;           painter.DrawInputText(buf.ToString(), cur); }
                        else if (lineMove > 0) { cur = buf.Length;  painter.DrawInputText(buf.ToString(), cur); }
                        else if (scroll != 0) { ApplyScroll(scroll); }
                        else if (_clickCommand is { } clicked)
                        {
                            _clickCommand = null;
                            // Only the idle main input runs a chip click, and only on an
                            // empty line, so a half-typed message is never lost or sent.
                            if (!interactive && buf.Length == 0)
                            {
                                suggestions.HideSuggestions(""); sugVis = false;
                                return clicked;
                            }
                            if (!interactive)
                                painter.ShowToast("Clear the input line, then click HOST again.");
                        }
                        continue;
                    }
                    if (atVis) { suggestions.HideAtSuggestions(buf.ToString()); atVis = false; continue; }
                    if (sugVis) { suggestions.HideSuggestions(buf.ToString()); sugVis = false; continue; }
                    if (CurrentTurnCts is { } cts && !cts.IsCancellationRequested) { cts.Cancel(); continue; }
                    buf.Clear(); cur = 0; painter.DrawInputText("", 0); continue;
                }

                if (k.Key == ConsoleKey.Enter)
                {
                    if (atVis && suggestions.AtSearchIndex >= 0 &&
                        suggestions.AtSearchIndex < suggestions.AtResults.Count)
                    {
                        var atPos = AnsiSuggestionOverlay.FindAtStart(buf.ToString(), cur);
                        if (atPos >= 0)
                        {
                            var path = suggestions.AtResults[suggestions.AtSearchIndex];
                            buf.Remove(atPos, cur - atPos);
                            buf.Insert(atPos, "@" + path + " ");
                            cur = atPos + path.Length + 2;
                        }
                        suggestions.HideAtSuggestions(buf.ToString()); atVis = false;
                        painter.DrawInputText(buf.ToString(), cur);
                        continue;
                    }

                    if (sugVis && suggestions.SuggestionIndex >= 0 &&
                        suggestions.SuggestionIndex < suggestions.FilteredCommands.Count)
                    {
                        var sel = suggestions.FilteredCommands[suggestions.SuggestionIndex].Name;
                        buf.Clear(); buf.Append(sel); cur = sel.Length;
                    }

                    suggestions.HideSuggestions(buf.ToString());
                    suggestions.HideAtSuggestions(buf.ToString()); atVis = false;
                    var text = buf.ToString();
                    painter.Write($"{AnsiPainter.E}[?25l{AnsiPainter.R}");
                    AnsiPainter.Flush();
                    if (string.IsNullOrWhiteSpace(text)) continue;

                    if (!interactive && (painter.IsStreaming || CurrentTurnCts is not null))
                    {
                        if (text.Trim() is "/quit" or "/exit" or "/q" or "quit" or "exit" or "q")
                        {
                            CurrentTurnCts?.Cancel();
                            buf.Clear(); cur = 0;
                            painter.Write($"{AnsiPainter.E}[?25h");
                            painter.DrawInputText("", 0);
                            continue;
                        }
                        if (!(TryDispatchDuringTurn?.Invoke(text) ?? false))
                            painter.EnqueueUserMessage(text);
                        buf.Clear(); cur = 0;
                        painter.Write($"{AnsiPainter.E}[?25h");
                        painter.DrawInputText("", 0);
                        continue;
                    }

                    if (_inputHistory.Count == 0 || _inputHistory[^1] != text)
                        _inputHistory.Add(text);
                    _historyIndex = -1;
                    return text;
                }

                if (k.Key == ConsoleKey.Tab && atVis && suggestions.AtResults.Count > 0)
                {
                    var atPos = AnsiSuggestionOverlay.FindAtStart(buf.ToString(), cur);
                    if (atPos >= 0)
                    {
                        var path = suggestions.AtResults[suggestions.AtSearchIndex >= 0 ? suggestions.AtSearchIndex : 0];
                        buf.Remove(atPos, cur - atPos);
                        buf.Insert(atPos, "@" + path + " ");
                        cur = atPos + path.Length + 2;
                    }
                    suggestions.HideAtSuggestions(buf.ToString()); atVis = false;
                    painter.DrawInputText(buf.ToString(), cur);
                    continue;
                }

                if (k.Key == ConsoleKey.Tab && sugVis && suggestions.FilteredCommands.Count > 0)
                {
                    var idx  = suggestions.SuggestionIndex >= 0 ? suggestions.SuggestionIndex : 0;
                    var comp = suggestions.FilteredCommands[idx].Name;
                    buf.Clear(); buf.Append(comp); cur = comp.Length;
                    suggestions.UpdateSuggestions(comp, ref sugVis);
                    painter.DrawInputText(buf.ToString(), cur);
                    continue;
                }

                if (k.Key == ConsoleKey.UpArrow && atVis && suggestions.AtResults.Count > 0)
                { suggestions.MoveAtSelection(-1); suggestions.DrawAtSuggestions(buf.ToString()); continue; }
                if (k.Key == ConsoleKey.DownArrow && atVis && suggestions.AtResults.Count > 0)
                { suggestions.MoveAtSelection(+1); suggestions.DrawAtSuggestions(buf.ToString()); continue; }

                if (k.Key == ConsoleKey.UpArrow && sugVis && suggestions.FilteredCommands.Count > 0)
                { suggestions.MoveSuggestionSelection(-1); suggestions.DrawSuggestions(buf.ToString()); continue; }
                if (k.Key == ConsoleKey.DownArrow && sugVis && suggestions.FilteredCommands.Count > 0)
                { suggestions.MoveSuggestionSelection(+1); suggestions.DrawSuggestions(buf.ToString()); continue; }

                if (k.Key == ConsoleKey.UpArrow && !sugVis && !atVis && _inputHistory.Count > 0)
                {
                    if (_historyIndex < _inputHistory.Count - 1) _historyIndex++;
                    var entry = _inputHistory[_inputHistory.Count - 1 - _historyIndex];
                    buf.Clear(); buf.Append(entry); cur = buf.Length;
                    painter.DrawInputText(buf.ToString(), cur);
                    continue;
                }
                if (k.Key == ConsoleKey.DownArrow && !sugVis && !atVis && _historyIndex >= 0)
                {
                    _historyIndex--;
                    var entry = _historyIndex < 0 ? "" : _inputHistory[_inputHistory.Count - 1 - _historyIndex];
                    buf.Clear(); buf.Append(entry); cur = buf.Length;
                    painter.DrawInputText(buf.ToString(), cur);
                    continue;
                }

                if (k.Key == ConsoleKey.B && k.Modifiers.HasFlag(ConsoleModifiers.Alt))
                { cur = MoveWordBackward(buf.ToString(), cur); painter.DrawInputText(buf.ToString(), cur); continue; }
                if (k.Key == ConsoleKey.F && k.Modifiers.HasFlag(ConsoleModifiers.Alt))
                { cur = MoveWordForward(buf.ToString(), cur); painter.DrawInputText(buf.ToString(), cur); continue; }
                if (k.Key == ConsoleKey.LeftArrow && k.Modifiers.HasFlag(ConsoleModifiers.Alt))
                { cur = 0; painter.DrawInputText(buf.ToString(), cur); continue; }
                if (k.Key == ConsoleKey.RightArrow && k.Modifiers.HasFlag(ConsoleModifiers.Alt))
                { cur = buf.Length; painter.DrawInputText(buf.ToString(), cur); continue; }

                if (k.Key == ConsoleKey.LeftArrow && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                { cur = MoveWordBackward(buf.ToString(), cur); painter.DrawInputText(buf.ToString(), cur); continue; }
                if (k.Key == ConsoleKey.RightArrow && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                { cur = MoveWordForward(buf.ToString(), cur); painter.DrawInputText(buf.ToString(), cur); continue; }

                if (k.Key == ConsoleKey.LeftArrow)  { if (cur > 0)            cur--; painter.DrawInputText(buf.ToString(), cur); continue; }
                if (k.Key == ConsoleKey.RightArrow) { if (cur < buf.Length)   cur++; painter.DrawInputText(buf.ToString(), cur); continue; }
                if (k.Key == ConsoleKey.Home)        { cur = 0;               painter.DrawInputText(buf.ToString(), cur); continue; }
                if (k.Key == ConsoleKey.End)         { cur = buf.Length;      painter.DrawInputText(buf.ToString(), cur); continue; }

                if (k.Key == ConsoleKey.PageUp)
                {
                    painter.ScrollPageUp();
                    painter.PaintConvThrottled(force: true);
                    continue;
                }
                if (k.Key == ConsoleKey.PageDown)
                {
                    painter.ScrollPageDown();
                    painter.PaintConvThrottled(force: true);
                    continue;
                }

                if (k.Key == ConsoleKey.Home && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                { painter.ScrollToTop(); painter.PaintConvThrottled(force: true); continue; }
                if (k.Key == ConsoleKey.End && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                { painter.ScrollToBottom(); painter.PaintConvThrottled(force: true); continue; }

                if (k.Key == ConsoleKey.Backspace)
                {
                    if (cur > 0)
                    {
                        buf.Remove(cur - 1, 1); cur--;
                        var bs = buf.ToString();
                        suggestions.UpdateSuggestions(bs, ref sugVis);
                        if (!sugVis) suggestions.UpdateAtSearch(bs, cur, ref atVis);
                        painter.DrawInputText(bs, cur);
                    }
                    continue;
                }

                if (k.Key == ConsoleKey.Delete)
                {
                    if (cur < buf.Length)
                    {
                        buf.Remove(cur, 1);
                        var ds = buf.ToString();
                        suggestions.UpdateSuggestions(ds, ref sugVis);
                        if (!sugVis) suggestions.UpdateAtSearch(ds, cur, ref atVis);
                        painter.DrawInputText(ds, cur);
                    }
                    continue;
                }

                if (k.Key == ConsoleKey.U && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    buf.Clear(); cur = 0;
                    suggestions.HideSuggestions(""); sugVis = false;
                    painter.DrawInputText("", 0);
                    continue;
                }

                if (k.Key == ConsoleKey.W && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    if (buf.Length > 0 && cur > 0)
                    {
                        var end = cur;
                        while (end > 0 && buf[end - 1] == ' ') end--;
                        while (end > 0 && buf[end - 1] != ' ') end--;
                        buf.Remove(end, cur - end);
                        cur = end;
                        suggestions.UpdateSuggestions(buf.ToString(), ref sugVis);
                        painter.DrawInputText(buf.ToString(), cur);
                    }
                    continue;
                }

                if (k.KeyChar != '\0' && !char.IsControl(k.KeyChar))
                {
                    buf.Insert(cur, k.KeyChar); cur++;
                    var cs = buf.ToString();
                    suggestions.UpdateSuggestions(cs, ref sugVis);
                    if (!sugVis) suggestions.UpdateAtSearch(cs, cur, ref atVis);
                    painter.DrawInputText(cs, cur);
                }
            }
        }
        finally
        {
            _liveMainInput = null;
            Console.TreatControlCAsInput = prev;
            painter.Write($"{AnsiPainter.E}[?2004l");
            AnsiPainter.Flush();
        }
    }

    internal char ReadMenuKey(params char[] allowed)
    {
        var prev = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;
        try
        {
            while (true)
            {
                var result = terminal.TryReadKey();
                if (result is null) { Thread.Sleep(20); continue; }
                var k = result.Value;

                if (k.Key == ConsoleKey.Escape)
                {
                    if (!Console.KeyAvailable) { var ms = 0; while (!Console.KeyAvailable && ms < 50) { Thread.Sleep(1); ms++; } }
                    if (Console.KeyAvailable) { TryReadEscapeSequence(); continue; }
                    return '\0';
                }

                if (k.Key == ConsoleKey.C && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    if (CtrlCCancelsPrompt) throw new PromptCancelledException();
                    ProcessWatchdog.ScheduleHardKill();
                    OnSafeExit();
                    Environment.Exit(0);
                }

                var ch = char.ToLowerInvariant(k.KeyChar);
                foreach (var a in allowed)
                    if (ch == char.ToLowerInvariant(a)) return ch;
            }
        }
        finally { Console.TreatControlCAsInput = prev; }
    }

    /// <summary>
    /// Standardized selection menu: renders <paramref name="options"/> in the input lane
    /// (like the <c>@</c> overlay) and lets the user navigate with ↑/↓, select with Enter,
    /// or cancel with Esc. Returns the chosen option, or <c>null</c> on cancel.
    /// </summary>
    public Task<string?> SelectOptionAsync(string title, IReadOnlyList<string> options, int initial, CancellationToken ct)
    {
        if (options.Count == 0) return Task.FromResult<string?>(null);

        var saved = SnapshotBgInput();
        StopBackgroundInput();

        string? ans;
        try { ans = ReadSelectMenu(title, options, initial, ct); }
        finally
        {
            painter.ClearLane();
            painter.Paint();
            StartBackgroundInput(saved);
        }
        return Task.FromResult(ans);
    }

    private string? ReadSelectMenu(string title, IReadOnlyList<string> options, int initial, CancellationToken ct)
    {
        var count = options.Count;
        var selected = Math.Clamp(initial, 0, count - 1);

        void Repaint() => painter.PaintSelectMenu(title, options, selected);
        Repaint();

        var prev = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;
        try
        {
            while (true)
            {
                if (ct.IsCancellationRequested) return null;

                var result = terminal.TryReadKey();
                if (result is null) { Thread.Sleep(20); continue; }
                var k = result.Value;

                if (k.Key == ConsoleKey.Escape)
                {
                    if (!Console.KeyAvailable) { var ms = 0; while (!Console.KeyAvailable && ms < 50) { Thread.Sleep(1); ms++; } }
                    if (Console.KeyAvailable) { TryReadEscapeSequence(); continue; }
                    return null;
                }

                if (k.Key == ConsoleKey.C && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    if (CtrlCCancelsPrompt) throw new PromptCancelledException();
                    ProcessWatchdog.ScheduleHardKill();
                    OnSafeExit();
                    Environment.Exit(0);
                }

                if (k.Key is ConsoleKey.UpArrow or ConsoleKey.LeftArrow)
                { selected = (selected - 1 + count) % count; Repaint(); continue; }
                if (k.Key is ConsoleKey.DownArrow or ConsoleKey.RightArrow or ConsoleKey.Tab)
                { selected = (selected + 1) % count; Repaint(); continue; }

                if (k.Key == ConsoleKey.Enter)
                    return options[selected];

                // Digit keys (matching the [N] labels) jump-and-confirm.
                if (k.KeyChar is >= '1' and <= '9')
                {
                    var idx = k.KeyChar - '0' - 1;
                    if (idx < count) return options[idx];
                }
            }
        }
        finally { Console.TreatControlCAsInput = prev; }
    }

    private PermissionResponse ReadPermissionMenu(string title, string summary)
    {
        var options = new (string Label, PermissionResponse Resp)[]
        {
            ($"{AnsiPainter.B}{AnsiPainter.Fg}[y]{AnsiPainter.R}{AnsiPainter.BgInput} Allow",     PermissionResponse.Allow),
            ($"{AnsiPainter.B}{AnsiPainter.Fc}[a]{AnsiPainter.R}{AnsiPainter.BgInput} Allow all", PermissionResponse.AllowAll),
            ($"{AnsiPainter.B}{AnsiPainter.Fy}[n]{AnsiPainter.R}{AnsiPainter.BgInput} Deny",      PermissionResponse.Deny),
            ($"{AnsiPainter.B}{AnsiPainter.Fr}[!]{AnsiPainter.R}{AnsiPainter.BgInput} Deny all",  PermissionResponse.DenyAll),
        };
        var labels = options.Select(o => o.Label).ToArray();

        var selected = 0;
        painter.PaintPermissionMenu(title, summary, labels, selected);

        var prev = Console.TreatControlCAsInput;
        Console.TreatControlCAsInput = true;
        try
        {
            while (true)
            {
                var result = terminal.TryReadKey();
                if (result is null) { Thread.Sleep(20); continue; }
                var k = result.Value;

                if (k.Key is ConsoleKey.UpArrow or ConsoleKey.LeftArrow)
                {
                    selected = (selected - 1 + options.Length) % options.Length;
                    painter.PaintPermissionMenu(title, summary, labels, selected);
                    continue;
                }
                if (k.Key is ConsoleKey.DownArrow or ConsoleKey.RightArrow or ConsoleKey.Tab)
                {
                    selected = (selected + 1) % options.Length;
                    painter.PaintPermissionMenu(title, summary, labels, selected);
                    continue;
                }
                if (k.Key == ConsoleKey.Enter) return options[selected].Resp;

                if (k.KeyChar is 'y' or 'Y') return PermissionResponse.Allow;
                if (k.KeyChar is 'n' or 'N') return PermissionResponse.Deny;
                if (k.KeyChar is 'a' or 'A') return PermissionResponse.AllowAll;
                if (k.KeyChar == '!')         return PermissionResponse.DenyAll;

                if (k.Key == ConsoleKey.Escape)
                {
                    if (!Console.KeyAvailable) { var ms = 0; while (!Console.KeyAvailable && ms < 50) { Thread.Sleep(1); ms++; } }
                    if (Console.KeyAvailable) TryReadEscapeSequence();
                    continue;
                }

                if (k.Key == ConsoleKey.C && k.Modifiers.HasFlag(ConsoleModifiers.Control))
                {
                    ProcessWatchdog.ScheduleHardKill();
                    OnSafeExit();
                    Environment.Exit(0);
                }
            }
        }
        finally { Console.TreatControlCAsInput = prev; }
    }

    private void CopyToClipboard(string text)
    {
        try { painter.CopyToClipboardOsc52(text); }
        catch { }

        try { WriteClipboardBridge(text); }
        catch { }

        try
        {
            ProcessStartInfo psi;
            if (File.Exists("/usr/bin/pbcopy"))
                psi = new("pbcopy") { RedirectStandardInput = true, UseShellExecute = false };
            else if (File.Exists("/usr/bin/xclip") || File.Exists("/usr/local/bin/xclip"))
                psi = new("xclip", "-selection clipboard") { RedirectStandardInput = true, UseShellExecute = false };
            else
                return;

            var p = Process.Start(psi);
            if (p is null) return;
            p.StandardInput.Write(text);
            p.StandardInput.Close();
            p.WaitForExit(2000);
        }
        catch { }
    }

    private static void WriteClipboardBridge(string text)
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".openmono");
        if (!Directory.Exists(dir)) return;

        var target = Path.Combine(dir, ".clipboard-out");
        var tmp    = Path.Combine(dir, ".clipboard-out.tmp");
        File.WriteAllText(tmp, text);
        File.Move(tmp, target, overwrite: true);
    }

    private static string? ReadClipboard()
    {
        try
        {
            ProcessStartInfo psi;
            if (File.Exists("/usr/bin/pbpaste"))
                psi = new("pbpaste") { RedirectStandardOutput = true, UseShellExecute = false };
            else
                psi = new("xclip", "-selection clipboard -o") { RedirectStandardOutput = true, UseShellExecute = false };

            var p = Process.Start(psi);
            if (p is null) return null;
            var t = p.StandardOutput.ReadToEnd();
            p.WaitForExit(2000);
            return t;
        }
        catch { return null; }
    }

    /// <summary>
    /// Reads the clipboard as a binary image when the clipboard holds one.
    /// Supports X11 (<c>xclip</c>) and Wayland (<c>wl-paste</c>), enumerating
    /// available targets and, if an <c>image/*</c> target is present, fetching
    /// its bytes. Returns (mimeType, bytes) or null if the clipboard holds no
    /// image / the tooling is unavailable / the image is oversized. This is the
    /// path that makes Ctrl+V with an image work.
    /// </summary>
    private static (string mime, byte[] bytes)? ReadBinaryClipboard()
    {
        try
        {
            var env = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY");
            if (!string.IsNullOrEmpty(env))
                return TryReadBinaryClipboardWayland();

            // -t TARGETS -o lists the available targets; plain `-t` (no target
            // argument) makes xclip error out, which used to kill every X11 paste.
            ProcessStartInfo psi = new("xclip", new[] { "-selection", "clipboard", "-t", "TARGETS", "-o" }) { RedirectStandardOutput = true, UseShellExecute = false };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var targets = ReadProbeOutput(p);

            var mime = FirstImageMime(targets);
            if (mime is null) return null;

            // Fetch the raw bytes for that MIME target (ArgumentList so the
            // MIME can never be shell-interpolated).
            ProcessStartInfo psi2 = new("xclip", new[] { "-selection", "clipboard", "-t", mime, "-o" }) { RedirectStandardOutput = true, UseShellExecute = false };
            using var p2 = Process.Start(psi2);
            if (p2 is null) return null;
            var bytes = ReadOutputBytes(p2);
            return bytes.Length > 0 ? (mime, bytes) : null;
        }
        catch { return null; }
    }

    private static (string mime, byte[] bytes)? TryReadBinaryClipboardWayland()
    {
        try
        {
            ProcessStartInfo psi = new("wl-paste", new[] { "--types" }) { RedirectStandardOutput = true, UseShellExecute = false };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var targets = ReadProbeOutput(p);

            var mime = FirstImageMime(targets);
            if (mime is null) return null;

            ProcessStartInfo psi2 = new("wl-paste", new[] { "--type", mime }) { RedirectStandardOutput = true, UseShellExecute = false };
            using var p2 = Process.Start(psi2);
            if (p2 is null) return null;
            var bytes = ReadOutputBytes(p2);
            return bytes.Length > 0 ? (mime, bytes) : null;
        }
        catch { return null; }
    }

    private static string? FirstImageMime(string targets)
    {
        foreach (var line in targets.Split('\n'))
        {
            var t = line.Trim();
            if (t.StartsWith("image/", StringComparison.Ordinal))
                return t;
        }
        return null;
    }

    // Hard cap so a huge clipboard image cannot OOM the TUI; reads also carry a
    // wall-clock timeout — a hung xclip/wl-paste is killed instead of blocking
    // the input thread forever.
    private const int MaxClipboardImageBytes = 20 * 1024 * 1024;
    private const int ClipboardReadTimeoutMs = 2000;

    /// <summary>
    /// Reads a small text probe (TARGETS / --types) from stdout through the
    /// same bounded read as the image fetch: a hung clipboard owner gets the
    /// 2s deadline and is killed, instead of blocking ReadToEnd() (and the TUI
    /// input thread) until the tool exits on its own.
    /// </summary>
    internal static string ReadProbeOutput(Process p) =>
        Encoding.UTF8.GetString(ReadOutputBytes(p));

    /// <summary>
    /// Reads the process standard output as raw bytes (not text), preserving
    /// binary image data. Bounded by <see cref="MaxClipboardImageBytes"/> and a
    /// <see cref="ClipboardReadTimeoutMs"/> timeout; on either limit the process
    /// is killed and an empty array is returned.
    /// </summary>
    private static byte[] ReadOutputBytes(Process p)
    {
        using var ms = new MemoryStream();
        var stream = p.StandardOutput.BaseStream;
        var buffer = new byte[81920];
        var deadline = Environment.TickCount64 + ClipboardReadTimeoutMs;
        try
        {
            while (true)
            {
                var remainingMs = deadline - Environment.TickCount64;
                if (remainingMs <= 0) return Array.Empty<byte>();
                var readTask = stream.ReadAsync(buffer, 0, buffer.Length);
                if (!readTask.Wait((int)Math.Min(remainingMs, int.MaxValue - 1))) return Array.Empty<byte>();
                var n = readTask.Result;
                if (n <= 0) break;
                ms.Write(buffer, 0, n);
                if (ms.Length > MaxClipboardImageBytes)
                    return Array.Empty<byte>();
            }
        }
        catch { return Array.Empty<byte>(); }
        finally
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
        }
        return ms.ToArray();
    }

    /// <summary>
    /// Drains any images stashed by a binary-clipboard paste and returns them
    /// (and clears the stash). Callers use the result as the <c>imageParts</c>
    /// argument to RunTurnAsync.
    /// </summary>
    public IReadOnlyList<ImagePart>? GetPendingImageParts()
    {
        lock (_pendingImagePartsLock)
        {
            var count = _pendingImageParts.Count;
            var outParts = count > 0 ? _pendingImageParts.ToArray() : null;
            _pendingImageParts.Clear();
            return outParts;
        }
    }

    /// <summary>True when the active model can't see images (server reports no vision,
    /// or vision is disabled). Used to warn at paste time instead of failing at send time.</summary>
    public Func<bool>? ImagesUnsupported { get; set; }

    private void StashImagePart(string mime, byte[] bytes)
    {
        lock (_pendingImagePartsLock)
            _pendingImageParts.Add(new ImagePart($"data:{mime};base64,{Convert.ToBase64String(bytes)}"));
        painter.ShowToast(ImagesUnsupported?.Invoke() == true
            ? $"[image] pasted ({mime}, {bytes.Length / 1024}KB) — this model can't see images; only a note will be sent"
            : $"[image] pasted ({mime}, {bytes.Length / 1024}KB) — send with Enter");
    }

    /// <summary>
    /// Attempts a binary image paste. Returns <c>true</c> if an image was found
    /// and stashed (caller should skip the text paste); <c>false</c> if the
    /// clipboard holds no image (caller falls through to normal text paste).
    /// </summary>
    private bool PasteImage()
    {
        if (ReadBinaryClipboard() is not { } result)
            return false;

        var (mime, bytes) = result;
        if (bytes.Length == 0) return false;
        StashImagePart(mime, bytes);
        return true;
    }
}
