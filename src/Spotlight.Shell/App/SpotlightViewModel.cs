using System.Collections.Concurrent;
using Spotlight.Core.Ai;
using Spotlight.Core.Markdown;
using Spotlight.Core.Models;
using Spotlight.Core.Routing;
using Spotlight.Core.Settings;

namespace Spotlight.Shell.App;

/// <summary>The high-level UI state of the spotlight panel.</summary>
internal enum SpotlightState
{
    /// <summary>No answer in flight; only the query pill is shown.</summary>
    Idle,

    /// <summary>Query submitted, awaiting the first token. The "Looking into it…" pill is shown.</summary>
    Looking,

    /// <summary>An answer is streaming in (rows are being appended).</summary>
    Streaming,

    /// <summary>The stream completed successfully.</summary>
    Answered,

    /// <summary>The stream (or a precondition such as a missing key) failed.</summary>
    Error,

    /// <summary>Settings mode (gear/panel). Parallel mode wired by Task 8 — seam only.</summary>
    Settings,
}

/// <summary>One rendered answer row. A row is a single visual line of text.</summary>
internal sealed class AnswerRow
{
    public AnswerRow(string text, bool isError = false, bool isCitation = false)
    {
        _text = text;
        IsError = isError;
        IsCitation = isCitation;
        Display = text;
    }

    private string _text;

    /// <summary>The row's current RAW text (tokens are appended in place while streaming).</summary>
    public string Text => _text;

    /// <summary>Red-tinted error row (renderer colours it). </summary>
    public bool IsError { get; }

    /// <summary>Dimmed citation-chip row (renderer dims it).</summary>
    public bool IsCitation { get; }

    /// <summary>Markdown block kind, set by the view model after classifying <see cref="Text"/>.</summary>
    public Spotlight.Core.Markdown.MarkdownBlock Block { get; internal set; } = Spotlight.Core.Markdown.MarkdownBlock.Paragraph;

    /// <summary>Display text with block markers stripped (falls back to <see cref="Text"/>).</summary>
    public string Display { get; internal set; }

    /// <summary>List number for <see cref="Spotlight.Core.Markdown.MarkdownBlock.Ordered"/> rows; else 0.</summary>
    public int OrderedNumber { get; internal set; }

    internal void Append(string s) => _text += s;
}

/// <summary>
/// Orchestrates Ask-AI: routes the submitted query, validates settings, starts a background
/// stream, and exposes the ordered answer rows + state for the renderer.
///
/// THREADING CONTRACT (critical):
///   - The render/message thread is the SINGLE writer of the rows + state. It calls
///     <see cref="Submit"/>, <see cref="Cancel"/>, and <see cref="Drain"/> (once per frame).
///   - The background streaming task NEVER touches rows/state directly; it only enqueues
///     <see cref="AiStreamEvent"/> values onto a <see cref="ConcurrentQueue{T}"/>.
///   - <see cref="Drain"/> dequeues those events on the message thread and applies them.
///   This keeps all DirectWrite/Direct2D-visible mutation on the message thread.
/// </summary>
internal sealed class SpotlightViewModel
{
    private readonly IAiClient _client;
    private readonly QueryRouter _router = new();
    private readonly string? _systemPrompt;
    private readonly Func<SettingsModel> _settingsLoader;

    // Background -> message-thread hand-off. The streaming task is the only enqueuer; Drain
    // (message thread) is the only dequeuer. Thread-safe by construction. Each event carries
    // its generation so Drain can drop stragglers from a cancelled/superseded stream.
    private readonly ConcurrentQueue<GenEvent> _events = new();

    /// <summary>A stream event tagged with the generation that produced it.</summary>
    private sealed record GenEvent(AiStreamEvent Event, int Generation);

    // Rows + state are owned by the message thread (mutated only in Submit/Cancel/Drain).
    // _rows is the RAW accumulation (tokens appended in place). _displayRows is the classified,
    // fence-delimiter-filtered view rebuilt at the end of each Drain and exposed via Rows.
    private readonly List<AnswerRow> _rows = new();
    private readonly List<AnswerRow> _displayRows = new();

    // Pending attachments to send with the NEXT Submit (paperclip → file picker → AddAttachment).
    // Message-thread-only: mutated solely by AddAttachment/RemoveAttachment/Submit/Reset, all of
    // which the threading contract requires to run on the message thread. Submit captures a SNAPSHOT
    // and then clears this, so the background stream is unaffected by later list mutation.
    private readonly List<AiAttachment> _attachments = new();

    private CancellationTokenSource? _cts;
    // The generation a streaming task belongs to. Drain ignores events whose generation is
    // stale (a newer Submit/Cancel happened), so late events from a cancelled stream are
    // dropped instead of corrupting the new answer.
    private int _generation;

    /// <summary>Invoked (on the message thread, from Submit) when the user must add a key.
    /// Task 8 wires this to actually open the settings panel; may be null.</summary>
    public Action? RequestOpenSettings { get; set; }

    public SpotlightViewModel(IAiClient client, string? systemPrompt, Func<SettingsModel> settingsLoader)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _systemPrompt = systemPrompt;
        _settingsLoader = settingsLoader ?? throw new ArgumentNullException(nameof(settingsLoader));
    }

    /// <summary>Current UI state. Read on the message thread (render path).</summary>
    public SpotlightState State { get; private set; } = SpotlightState.Idle;

    /// <summary>The most recently submitted query (routed form), shown as the bold title at the
    /// top of the answer card in the Answered/Streaming/Error states. Empty in Idle.
    /// Set at Submit (so it is populated before the morph, while Looking is still active);
    /// cleared by <see cref="Reset"/>. Read on the message thread.</summary>
    public string Question { get; private set; } = string.Empty;

    /// <summary>The ordered answer rows: classified for Markdown and with ``` fence-delimiter
    /// lines filtered out. Read-only snapshot for the renderer (message thread). Rebuilt by
    /// <see cref="Drain"/> from the raw <see cref="_rows"/> accumulation.</summary>
    public IReadOnlyList<AnswerRow> Rows => _displayRows;

    /// <summary>The pending attachments queued for the next <see cref="Submit"/>. Read-only snapshot
    /// for the renderer/host (message thread). Mutated only via <see cref="AddAttachment"/> /
    /// <see cref="RemoveAttachment"/> / <see cref="Submit"/> / <see cref="Reset"/>.</summary>
    public IReadOnlyList<AiAttachment> Attachments => _attachments;

    /// <summary>True when at least one attachment is pending — handy for the chip-row layout reservation.</summary>
    public bool HasAttachments => _attachments.Count > 0;

    /// <summary>
    /// Adds a pending attachment to send with the next <see cref="Submit"/>. MUST be called on the
    /// message thread (the host drains its picker-result queue there and calls this per attachment).
    /// </summary>
    public void AddAttachment(AiAttachment a)
    {
        if (a is null) return;
        _attachments.Add(a);
    }

    /// <summary>
    /// Removes the pending attachment at <paramref name="index"/> (no-op when out of range — the
    /// chip ✕ hit rects are re-derived each frame, so a stale index is harmless). MUST be called on
    /// the message thread.
    /// </summary>
    public void RemoveAttachment(int index)
    {
        if (index < 0 || index >= _attachments.Count) return;
        _attachments.RemoveAt(index);
    }

    /// <summary>
    /// Handle Enter. Routes the query, validates settings, and starts a background stream.
    /// MUST be called on the message thread. Whitespace queries are ignored.
    /// </summary>
    public void Submit(string queryText)
    {
        if (string.IsNullOrWhiteSpace(queryText))
            return;

        // Cancel any in-flight stream and reset the answer for the new query.
        CancelInternal();
        _rows.Clear();
        _displayRows.Clear();
        DrainQueueNonApplying(); // discard any stragglers from the previous generation

        string query;
        try
        {
            RouterResult routed = _router.Route(queryText);
            query = routed.Query; // QueryAction.AskAi for v1
        }
        catch (ArgumentException)
        {
            return; // defensive: whitespace already filtered above
        }

        // The submitted query becomes the card title (displayed in Answered/Streaming/Error).
        // Set here — before the validation branch — so the title is populated while Looking is
        // still active (the morph runs on the transition out of Looking, not into it).
        Question = query;

        SettingsModel settings = _settingsLoader();

        // Validate before streaming. A missing/invalid key is the common case — surface it
        // inline and offer to open settings rather than firing a doomed request.
        if (!SettingsValidator.IsValid(settings))
        {
            State = SpotlightState.Error;
            _rows.Add(new AnswerRow("Add your API key in settings", isError: true));
            RebuildDisplayRows(); // surface the error row now (no Drain runs before this Submit returns)
            if (RequestOpenSettings is not null)
                RequestOpenSettings.Invoke();
            else
                Log("settings invalid and no RequestOpenSettings hook wired — would open settings.");
            return;
        }

        var endpoint = new AiEndpoint(settings.BaseUrl, settings.Model, settings.ApiKey!)
        {
            SystemPrompt = _systemPrompt,
        };

        // Enter the Looking state immediately. The card surface is shown while we wait for
        // the first token; the Apply(Token) path below transitions Looking → Streaming.
        State = SpotlightState.Looking;

        int generation = ++_generation;
        _cts = new CancellationTokenSource();
        CancellationToken ct = _cts.Token;

        // Capture a SNAPSHOT of the pending attachments so later list mutation (a new pick, a chip
        // remove, or the clear below) can't affect this in-flight stream. The snapshot is passed to
        // the background task; the pending list is cleared right after dispatch — these attachments
        // have been sent and must not ride along with the NEXT query.
        AiAttachment[] attachments = _attachments.ToArray();
        _attachments.Clear();

        // Background task: enqueue events only. No rows/state mutation here.
        // NOTE: ct is NOT passed as the scheduling token — a pre-cancelled token would prevent
        // the lambda from ever running (and its catch blocks would never execute). Cancellation
        // still flows correctly because ct is captured and passed into StreamAsync below.
        _ = Task.Run(async () =>
        {
            try
            {
                await foreach (AiStreamEvent ev in _client.StreamAsync(query, endpoint, attachments, ct: ct).ConfigureAwait(false))
                {
                    if (ct.IsCancellationRequested)
                        break;
                    _events.Enqueue(new GenEvent(ev, generation));
                }
            }
            catch (OperationCanceledException)
            {
                // Cancellation is normal on a new query / hide.
            }
            catch (Exception ex)
            {
                // The client contract says it surfaces failures as Error events, but guard
                // anyway so a background exception never tears down the process.
                _events.Enqueue(new GenEvent(AiStreamEvent.ForError(ex.Message), generation));
            }
        });
    }

    /// <summary>
    /// Drains queued stream events and applies them to rows/state. MUST be called once per
    /// frame on the message thread, before the render call.
    /// </summary>
    public void Drain()
    {
        while (_events.TryDequeue(out GenEvent? ev))
        {
            if (ev.Generation != _generation)
                continue; // stale event from a cancelled/superseded stream — drop it.
            Apply(ev.Event);
        }

        // Rows accumulate token-by-token, so (re)classify the whole answer each Drain. Answers
        // are short, so the full walk is cheap and keeps classification trivially idempotent.
        RebuildDisplayRows();
    }

    /// <summary>
    /// Rebuilds <see cref="_displayRows"/> (the rendered view) from the raw <see cref="_rows"/>
    /// accumulation. Streamed rows are classified via <see cref="MarkdownParser.ClassifyLine"/>
    /// while carrying ``` fenced-code state; fence-delimiter lines are dropped so they never
    /// render (the fence state still toggles, so lines between fences classify as CodeBlock).
    /// Citation/error rows are not Markdown: they pass through unclassified (Block=Paragraph,
    /// Display=Text). Runs on the message thread (only caller is <see cref="Drain"/>).
    /// </summary>
    private void RebuildDisplayRows()
    {
        _displayRows.Clear();
        bool insideFence = false;
        foreach (AnswerRow row in _rows)
        {
            if (row.IsCitation || row.IsError)
            {
                // Not Markdown — leave Block=Paragraph and Display=Text untouched.
                _displayRows.Add(row);
                continue;
            }

            ClassifiedLine classified = MarkdownParser.ClassifyLine(row.Text, ref insideFence);
            row.Block = classified.Block;
            row.Display = classified.Display;
            row.OrderedNumber = classified.OrderedNumber;

            // Drop the ``` delimiter line itself — it toggled insideFence above but must not show.
            if (classified.IsFenceDelimiter)
                continue;

            _displayRows.Add(row);
        }
    }

    private void Apply(AiStreamEvent ev)
    {
        switch (ev.Kind)
        {
            case AiStreamEventKind.Token:
                // First token of this stream: transition Looking → Streaming. Subsequent tokens
                // leave State alone (already Streaming). Done/Error from Looking still work
                // because those branches set their own terminal states unconditionally below.
                if (State == SpotlightState.Looking)
                    State = SpotlightState.Streaming;
                if (!string.IsNullOrEmpty(ev.TextDelta))
                    AppendDelta(ev.TextDelta);
                break;

            case AiStreamEventKind.Citation:
                if (ev.Citation is { } c)
                {
                    string label = string.IsNullOrWhiteSpace(c.Title) ? c.Url : c.Title;
                    _rows.Add(new AnswerRow($"[{c.Index}] {label}", isCitation: true));
                }
                break;

            case AiStreamEventKind.Done:
                State = SpotlightState.Answered;
                break;

            case AiStreamEventKind.Error:
                Log($"stream error: {ev.Error ?? "(null)"}");
                _rows.Add(new AnswerRow(ev.Error ?? "Something went wrong.", isError: true));
                State = SpotlightState.Error;
                break;
        }
    }

    /// <summary>
    /// Appends a token delta to the answer, splitting on newlines so each '\n' starts a NEW
    /// row. A leading newline closes the current row; consecutive newlines yield blank rows.
    /// </summary>
    private void AppendDelta(string delta)
    {
        // Normalise CRLF so a "\r\n" boundary produces a single row break.
        delta = delta.Replace("\r\n", "\n").Replace('\r', '\n');

        // Ensure there is a current (non-citation, non-error) row to append to.
        AnswerRow Current()
        {
            if (_rows.Count == 0 || _rows[^1].IsCitation || _rows[^1].IsError)
            {
                var row = new AnswerRow(string.Empty);
                _rows.Add(row);
                return row;
            }
            return _rows[^1];
        }

        int start = 0;
        for (int i = 0; i < delta.Length; i++)
        {
            if (delta[i] == '\n')
            {
                Current().Append(delta.Substring(start, i - start));
                // Newline: start a fresh row for whatever follows.
                _rows.Add(new AnswerRow(string.Empty));
                start = i + 1;
            }
        }
        if (start < delta.Length)
            Current().Append(delta.Substring(start));
    }

    /// <summary>
    /// Cancels any in-flight stream (new query OR Hide). MUST be called on the message thread.
    /// </summary>
    public void Cancel()
    {
        CancelInternal();
    }

    /// <summary>
    /// Resets to a clean Idle state: cancels any in-flight stream, clears the answer rows and
    /// any queued stragglers, and returns <see cref="State"/> to <see cref="SpotlightState.Idle"/>.
    /// Called when the overlay is summoned so each Alt+Space starts fresh (empty pill, no prior
    /// answer). MUST be called on the message thread.
    /// </summary>
    public void Reset()
    {
        CancelInternal();
        _rows.Clear();
        _displayRows.Clear();
        _attachments.Clear();
        DrainQueueNonApplying(); // drop any events from the just-cancelled generation
        Question = string.Empty;
        State = SpotlightState.Idle;
    }

    private void CancelInternal()
    {
        // Bump FIRST so Drain immediately drops any events from this generation.
        _generation++;
        // Detach the field before signalling so a concurrent Cancel() call on the old CTS
        // (via the background task's ct.Register callbacks) never sees a half-disposed object.
        // Disposal is deferred off the message thread: HttpClient may have registered callbacks
        // via ct.Register that are still running when Cancel() returns, and disposing the CTS
        // while those callbacks are in-flight throws ObjectDisposedException inside HttpClient.
        // Deferring onto a ThreadPool thread gives the in-flight stream time to unwind first.
        var old = _cts;
        _cts = null;
        if (old is not null)
        {
            old.Cancel();
            _ = Task.Run(() => { try { old.Dispose(); } catch { } });
        }
    }

    private void DrainQueueNonApplying()
    {
        while (_events.TryDequeue(out _)) { }
    }

    private static void Log(string m) => Console.WriteLine($"[SpotlightViewModel] {m}");
}
