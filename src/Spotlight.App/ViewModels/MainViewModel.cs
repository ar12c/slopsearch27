using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Spotlight.App.Abstractions;
using Spotlight.Core.Abstractions;
using Spotlight.Core.Ai;
using Spotlight.Core.Models;
using Spotlight.Core.Routing;

namespace Spotlight.App.ViewModels;

/// <summary>High-level state of the results region.</summary>
public enum ViewState
{
    /// <summary>Showing the app results list (default).</summary>
    Apps,

    /// <summary>Showing the streamed AI answer pane.</summary>
    AiAnswer,

    /// <summary>Showing an error message.</summary>
    Error,

    /// <summary>Nothing to show (no query, no results).</summary>
    Empty,
}

/// <summary>
/// One row in the results list. Either an app row (<see cref="App"/> set) or the
/// special always-present "Ask AI" row (<see cref="IsAskAi"/> true).
/// </summary>
public sealed class ResultRow
{
    public AppEntry? App { get; init; }

    public bool IsAskAi { get; init; }

    /// <summary>Label shown in the row.</summary>
    public required string DisplayText { get; init; }

    public static ResultRow ForApp(AppEntry app) =>
        new() { App = app, IsAskAi = false, DisplayText = app.DisplayName };

    public static ResultRow ForAskAi(string query) =>
        new() { App = null, IsAskAi = true, DisplayText = $"Ask AI: \"{query}\"" };
}

/// <summary>
/// View-model for the Spotlight window. Owns query routing, the results
/// collection, and the AI streaming lifecycle. UI-thread affinity for collection
/// and property mutations is provided by the caller marshalling onto the
/// <see cref="DispatcherQueue"/> supplied at construction.
/// </summary>
/// <remarks>
/// Debounce note: the view-model exposes <see cref="OnQueryChangedAsync"/> which
/// is synchronous-ish (routing is pure/in-memory). The ~120ms debounce is owned
/// by the window code-behind (a <c>DispatcherQueueTimer</c>) so that rapid
/// keystrokes coalesce before this method runs.
/// </remarks>
public sealed class MainViewModel : INotifyPropertyChanged
{
    private readonly IAppIndexService _index;
    private readonly QueryRouter _router;
    private readonly IAiService _ai;
    private readonly ILauncherService _launcher;
    private readonly DispatcherQueue _dispatcher;

    private CancellationTokenSource? _askCts;

    public MainViewModel(
        IAppIndexService index,
        QueryRouter router,
        IAiService ai,
        ILauncherService launcher,
        DispatcherQueue dispatcher,
        bool isApiKeyConfigured)
    {
        _index = index;
        _router = router;
        _ai = ai;
        _launcher = launcher;
        _dispatcher = dispatcher;
        _isApiKeyConfigured = isApiKeyConfigured;
    }

    public ObservableCollection<ResultRow> ResultRows { get; } = new();

    public ObservableCollection<Citation> Citations { get; } = new();

    private string _queryText = string.Empty;
    public string QueryText
    {
        get => _queryText;
        set => SetField(ref _queryText, value);
    }

    private int _selectedIndex = -1;
    public int SelectedIndex
    {
        get => _selectedIndex;
        set => SetField(ref _selectedIndex, value);
    }

    private ViewState _state = ViewState.Empty;
    public ViewState State
    {
        get => _state;
        set => SetField(ref _state, value);
    }

    private string _answerText = string.Empty;
    public string AnswerText
    {
        get => _answerText;
        set => SetField(ref _answerText, value);
    }

    private bool _isStreaming;
    public bool IsStreaming
    {
        get => _isStreaming;
        set => SetField(ref _isStreaming, value);
    }

    private string _errorText = string.Empty;
    public string ErrorText
    {
        get => _errorText;
        set => SetField(ref _errorText, value);
    }

    private bool _isApiKeyConfigured;
    public bool IsApiKeyConfigured
    {
        get => _isApiKeyConfigured;
        set => SetField(ref _isApiKeyConfigured, value);
    }

    /// <summary>
    /// Recompute results for the current query. Pure/in-memory; safe to call from
    /// the UI thread. Always appends the "Ask AI" row last when the query is
    /// non-empty. Cancels any in-flight AI call (a new query supersedes it).
    /// </summary>
    public void OnQueryChanged(string query)
    {
        QueryText = query;

        // A new query supersedes any in-flight answer and returns to app results.
        CancelInFlightAsk();

        var trimmed = (query ?? string.Empty).Trim();
        RouterResult result = _router.Route(trimmed, _index);

        ResultRows.Clear();
        foreach (var app in result.FilteredApps)
        {
            ResultRows.Add(ResultRow.ForApp(app));
        }

        // Ask AI row: hidden when query empty, otherwise always last.
        if (trimmed.Length > 0)
        {
            ResultRows.Add(ResultRow.ForAskAi(trimmed));
        }

        // Default selection: first row when present.
        SelectedIndex = ResultRows.Count > 0 ? 0 : -1;

        State = ResultRows.Count == 0 ? ViewState.Empty : ViewState.Apps;
        ErrorText = string.Empty;
    }

    /// <summary>
    /// Async-shaped wrapper retained for the window contract; routing itself is
    /// synchronous so this completes immediately.
    /// </summary>
    public Task OnQueryChangedAsync(string query)
    {
        OnQueryChanged(query);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Execute the default action for the current selection. Enter on an app row
    /// launches it; Enter on the Ask AI row (or when no app is selected) asks AI.
    /// </summary>
    public void ExecuteDefault()
    {
        var row = CurrentRow();
        if (row is null)
        {
            // No selection but a query exists -> ask AI as the fallback default.
            if (QueryText.Trim().Length > 0)
            {
                _ = AskAiAsync(QueryText.Trim());
            }
            return;
        }

        if (row.IsAskAi || row.App is null)
        {
            _ = AskAiAsync(QueryText.Trim());
        }
        else
        {
            Launch(row.App);
        }
    }

    /// <summary>Force the Ask AI flow regardless of the selected row (Shift+Enter).</summary>
    public void ExecuteAskAi()
    {
        var q = QueryText.Trim();
        if (q.Length > 0)
        {
            _ = AskAiAsync(q);
        }
    }

    /// <summary>Move the selection by <paramref name="delta"/> rows, clamped.</summary>
    public void MoveSelection(int delta)
    {
        if (ResultRows.Count == 0)
        {
            SelectedIndex = -1;
            return;
        }

        var next = SelectedIndex + delta;
        if (next < 0) next = 0;
        if (next >= ResultRows.Count) next = ResultRows.Count - 1;
        SelectedIndex = next;
    }

    private ResultRow? CurrentRow() =>
        SelectedIndex >= 0 && SelectedIndex < ResultRows.Count ? ResultRows[SelectedIndex] : null;

    /// <summary>Launch an app; keep the window open and show a brief error on failure.</summary>
    public void Launch(AppEntry app)
    {
        bool ok;
        try
        {
            ok = _launcher.Launch(app);
        }
        catch
        {
            ok = false;
        }

        if (!ok)
        {
            ErrorText = $"Couldn't launch {app.DisplayName}.";
        }
    }

    /// <summary>Open a citation URL in the default browser.</summary>
    public void OpenUrl(string url)
    {
        try
        {
            _launcher.OpenUrl(url);
        }
        catch
        {
            // Non-fatal: ignore launch failure for a source link.
        }
    }

    /// <summary>
    /// Stream an AI answer for <paramref name="question"/>. Marshals every
    /// mutation onto the UI <see cref="DispatcherQueue"/>. A new call cancels the
    /// previous one. When no API key is configured, routes to the Error state and
    /// never touches the network.
    /// </summary>
    public async Task AskAiAsync(string question, CancellationToken externalToken = default)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            return;
        }

        if (!IsApiKeyConfigured)
        {
            State = ViewState.Error;
            ErrorText = "No API key configured. Open Settings (gear icon) to add one.";
            return;
        }

        CancelInFlightAsk();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
        _askCts = cts;
        var ct = cts.Token;

        State = ViewState.AiAnswer;
        AnswerText = string.Empty;
        Citations.Clear();
        ErrorText = string.Empty;
        IsStreaming = true;

        try
        {
            await foreach (var evt in _ai.AskAsync(question, ct).WithCancellation(ct))
            {
                switch (evt)
                {
                    case AiStreamEvent.TokenDelta delta:
                        Post(() => AnswerText += delta.Text);
                        break;

                    case AiStreamEvent.Citations citations:
                        Post(() =>
                        {
                            Citations.Clear();
                            foreach (var c in citations.Sources)
                            {
                                Citations.Add(c);
                            }
                        });
                        break;

                    case AiStreamEvent.Error error:
                        Post(() =>
                        {
                            State = ViewState.Error;
                            ErrorText = error.Message;
                        });
                        break;

                    case AiStreamEvent.Done:
                        // Terminal success marker; loop will end.
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer query/ask; leave state to the new call.
        }
        catch (Exception ex)
        {
            Post(() =>
            {
                State = ViewState.Error;
                ErrorText = ex.Message;
            });
        }
        finally
        {
            if (ReferenceEquals(_askCts, cts))
            {
                Post(() => IsStreaming = false);
                _askCts = null;
            }
            cts.Dispose();
        }
    }

    /// <summary>Retry the last AI question (used by the error-state Retry button).</summary>
    public void RetryAsk() => ExecuteAskAi();

    private void CancelInFlightAsk()
    {
        var existing = _askCts;
        if (existing is not null)
        {
            try { existing.Cancel(); } catch { /* already disposed */ }
        }
    }

    /// <summary>Run <paramref name="action"/> on the UI thread (no-op marshalling if already there).</summary>
    private void Post(Action action)
    {
        if (_dispatcher.HasThreadAccess)
        {
            action();
        }
        else
        {
            _dispatcher.TryEnqueue(() => action());
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
