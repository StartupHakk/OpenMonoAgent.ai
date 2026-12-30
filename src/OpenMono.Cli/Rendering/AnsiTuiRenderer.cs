using OpenMono.Commands;
using OpenMono.Config;
using OpenMono.Llm;
using OpenMono.Permissions;
using OpenMono.Playbooks;
using OpenMono.Session;

namespace OpenMono.Rendering;

public sealed class AnsiTuiRenderer : IRenderer
{
    private readonly AnsiPainter           _painter;
    private readonly AnsiSuggestionOverlay _overlay;
    private readonly AnsiInputReader       _inputReader;
    private readonly ITerminal             _terminal;

    private volatile bool _inFullScreen;

    public AnsiTuiRenderer(AppConfig config, SessionState session, ITerminal terminal)
    {
        _terminal    = terminal;
        _painter     = new AnsiPainter(config, session, terminal);
        _overlay     = new AnsiSuggestionOverlay(config, _painter);
        _inputReader = new AnsiInputReader(_painter, _overlay, terminal);

        _painter.SetBgInputProvider(() => _inputReader.BgInputText);
        _painter.SetTurnActiveProvider(() => _inputReader.CurrentTurnCts is { } cts && !cts.IsCancellationRequested);
        _inputReader.OnSafeExit = SafeExit;
        // Warn at paste time when the active model can't see images.
        _inputReader.ImagesUnsupported = () => !config.VisionEnabled
            || OpenMono.Utils.ModelVision.Get(config.Llm.Endpoint, config.Llm.Model) == OpenMono.Utils.VisionState.No;

        terminal.InterruptRequested += _ => SafeExit();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SafeExit();
    }

    public void AddUserMessage(string text) => _painter.AddUserMessage(text);

    public char ReadMenuKey(params char[] allowed) => _inputReader.ReadMenuKey(allowed);

    public IDisposable BeginCancellablePrompts() => _inputReader.BeginCancellablePrompts();

    public void OnTokensUpdated() => _painter.OnTokensUpdated();

    /// <summary>Enables the <c>/models</c> overlay to complete to a configured backend name.</summary>
    public void SetBackendsProvider(Func<IReadOnlyCollection<BackendDefinition>?>? provider)
        => _overlay.SetBackendsProvider(provider);

    public string? DequeueMessage() => _painter.DequeueMessage();
    public int QueuedCount => _painter.QueuedCount;

    /// <summary>
    /// Injects a message from the reminder scheduler into the queue. The idle
    /// input reader picks it up automatically (see AnsiInputReader); during an
    /// active turn the conversation loop's dequeue provider drains it at the
    /// next tool seam.
    /// </summary>
    public void EnqueueScheduledMessage(string text) => _painter.EnqueueUserMessage(text);

    public CancellationTokenSource? CurrentTurnCts
    {
        get => _inputReader.CurrentTurnCts;
        set => _inputReader.CurrentTurnCts = value;
    }

    public void EnterFullScreen()
    {
        _painter.Sz();
        _painter.Write($"{AnsiPainter.E}[?1049h{AnsiPainter.E}[?1002h{AnsiPainter.E}[?1006h{AnsiPainter.E}[?25l{AnsiPainter.E}[2J");
        AnsiPainter.Flush();
        _inFullScreen = true;
        _painter.InvalidateCache();
        _painter.Paint();
    }

    public void ExitFullScreen()
    {
        if (!_inFullScreen) return;
        _inFullScreen = false;
        _terminal.WriteAsync($"{AnsiPainter.E}[?1000l{AnsiPainter.E}[?1002l{AnsiPainter.E}[?1006l{AnsiPainter.E}[?25h{AnsiPainter.E}[?1049l{AnsiPainter.R}").GetAwaiter().GetResult();
        Console.Out.Flush();
        try { Console.TreatControlCAsInput = false; } catch { }
    }

    internal void SafeExit()
    {
        if (!_inFullScreen) return;
        _inFullScreen = false;
        _painter.StopPaintThread();
        try
        {
            _terminal.WriteAsync($"{AnsiPainter.E}[?1000l{AnsiPainter.E}[?1002l{AnsiPainter.E}[?1006l{AnsiPainter.E}[?25h{AnsiPainter.E}[?1049l{AnsiPainter.R}\n").GetAwaiter().GetResult();
            Console.Out.Flush();
            try { Console.TreatControlCAsInput = false; } catch { }
        }
        catch {  }
    }

    public bool Verbose
    {
        get => _painter.Verbose;
        set => _painter.Verbose = value;
    }

    public void StartAssistantResponse()    => _painter.StartAssistantResponse();
    public void StreamText(string text)     => _painter.StreamText(text);
    public void EndAssistantResponse(TurnMetrics? metrics = null) => _painter.EndAssistantResponse(metrics);
    public void CommitStreamSegment()         => _painter.CommitStreamSegment();
    public void AppendThinking(string text) => _painter.AppendThinking(text, null);
    public void AppendThinking(string text, string? agentLabel) => _painter.AppendThinking(text, agentLabel);
    public void CollapseThinking(int n)     => _painter.CollapseThinking(n, null);
    public void CollapseThinking(int n, string? agentLabel) => _painter.CollapseThinking(n, agentLabel);
    public void ShowWaitingIndicator(string? label = null) => _painter.ShowWaitingIndicator(label, null);
    public void ShowWaitingIndicator(string? label, string? agentLabel) => _painter.ShowWaitingIndicator(label, agentLabel);
    public void ClearWaitingIndicator()     => _painter.ClearWaitingIndicator(null);
    public void ClearWaitingIndicator(string? agentLabel) => _painter.ClearWaitingIndicator(agentLabel);
    public void ShowToolProgress(string label) => _painter.ShowToolProgress(label);
    public void ClearToolProgress()            => _painter.ClearToolProgress();

    private static readonly HashSet<string> _silentTools =
        ["Glob", "FileRead", "ReadOutput", "FileWrite", "ListDirectory", "ToolSearch", "Grep"];

    public void WriteWelcome(string model, string endpoint) => _painter.WriteWelcome();
    public void WriteMarkdown(string md)                    => _painter.WriteMarkdown(md);
    public void WriteDebug(string message)                  {  }
    public void WriteToolStart(string n, string a)          { if (!_silentTools.Contains(n)) _painter.WriteToolStart(n, a); }
    public void WriteToolSuccess(string n)                  { if (!_silentTools.Contains(n)) _painter.WriteToolSuccess(n); }
    public void WriteToolError(string n, string e)          { if (!_silentTools.Contains(n)) _painter.WriteToolError(n, e); }
    public void WriteToolDenied(string n, string r)         => _painter.WriteToolDenied(n, r);
    public void WriteToolDiff(string diff)                  => _painter.WriteToolDiff(diff);
    public void WriteWarning(string m)                      => _painter.WriteWarning(m);
    public void WriteError(string m)                        => _painter.WriteError(m);
    public void WriteInfo(string m)                         => _painter.WriteInfo(m);
    public void WriteTodos(IReadOnlyList<TodoItem> todos)   => _painter.WriteTodos(todos);
    public void WriteToolContent(string n, string p, string c) => _painter.WriteToolContent(n, p, c);
    public void ClearConversation()                         => _painter.ClearConversation();

    public void EnableCommandSuggestions(CommandRegistry registry)
        => _inputReader.EnableCommandSuggestions(registry);

    public void SetCommandDuringTurnHandler(Func<string, bool> handler)
        => _inputReader.TryDispatchDuringTurn = handler;

    public string  ReadInput()                                   => _inputReader.ReadInput();
    public string? ShowCommandPicker(CommandRegistry registry)   => _inputReader.ShowCommandPicker(registry);

    public bool Interactive => true;

    /// <summary>
    /// Images stashed by a binary-clipboard paste (Ctrl+V with an image in the
    /// clipboard). Drained and cleared on each call — the caller should pass the
    /// result to RunTurnAsync as the imageParts argument.
    /// </summary>
    public IReadOnlyList<ImagePart>? PendingImageParts => _inputReader.GetPendingImageParts();

    public Task<string> AskUserAsync(string question, CancellationToken ct)
        => _inputReader.AskUserAsync(question, ct);

    public Task<string> AskUserAsync(string question, IReadOnlyList<string>? options, CancellationToken ct)
        => _inputReader.AskUserAsync(question, options, ct);

    /// <summary>Standardized selection menu (input-lane overlay, ↑/↓ + Enter, Esc cancels).</summary>
    public Task<string?> SelectOptionAsync(string title, IReadOnlyList<string> options, int initial, CancellationToken ct)
        => _inputReader.SelectOptionAsync(title, options, initial, ct);

    /// <summary>Masked secret prompt inside the TUI chat lane (no echo, no transcript).</summary>
    public Task<char[]?> AskSecretAsync(string question, CancellationToken ct)
        => _inputReader.AskSecretAsync(question, ct);

    public Task<PermissionResponse> AskPermissionAsync(string toolName, string summary, CancellationToken ct)
        => _inputReader.AskPermissionAsync(toolName, summary, ct);

    /// <summary>Distinct ELEVATED (sudo) consent card — red header, explicit warning.</summary>
    public Task<PermissionResponse> AskElevatedPermissionAsync(
        string toolName, string summary, string command, CancellationToken ct)
        => _inputReader.AskElevatedPermissionAsync(toolName, summary, command, ct);

    public Task<bool> RequestPlaybookApprovalAsync(PlaybookToolPlan plan, CancellationToken ct)
        => _inputReader.RequestPlaybookApprovalAsync(plan, ct);

    public void BeginTurn()
    {
        _painter.ClearThinking();
        _inputReader.StartBackgroundInput();
        _painter.StartPaintThread();
    }

    public void EndTurn()
    {
        _painter.ClearThinking();
        _painter.ClearStreaming();
        _inputReader.StopBackgroundInput();
        _painter.StopPaintThread();
        _painter.Paint();
    }
}
