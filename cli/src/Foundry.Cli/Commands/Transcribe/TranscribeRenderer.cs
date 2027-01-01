// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using Foundry.Cli.Commands.Chat.Input;
using Foundry.Core.Sdk.Dtos;
using Spectre.Console;

namespace Foundry.Cli.Commands.Transcribe;

/// <summary>
/// Pulsing-dot animated indicator drawn into the in-place transcript slot.
/// Picked by <see cref="ITranscribeRenderer.StartIndicator"/>. Each
/// indicator has its own colour but shares the same single pulsing-dot
/// animation (no spinner, no breathing dots).
/// </summary>
public enum TranscribeIndicator
{
    /// <summary>Coral-peach "{pulse} Recording".</summary>
    Recording,
    /// <summary>Sage-green "{pulse} Transcribing".</summary>
    Transcribing,
}

/// <summary>
/// Renders the transcribe input bar and the in-progress transcript. The
/// surface mirrors the chat REPL's prompt bar (cyan rule + chevron +
/// dim-grey placeholder); during a recording the placeholder is erased and
/// transcription text streams in dim grey at the cursor. On stop the line
/// is repainted in default colour, then a fresh prompt bar is drawn for
/// the next utterance. Behind a small interface so unit tests can capture
/// every call without involving Spectre.Console.
/// </summary>
public interface ITranscribeRenderer
{
    /// <summary>
    /// Paint a fresh input bar: cyan <see cref="Rule"/> separator, cyan
    /// chevron, dim-grey placeholder appropriate for the active key reader.
    /// </summary>
    void RenderPromptBar(bool spaceHoldSupported, bool micSupported = true);

    /// <summary>
    /// Erase the placeholder. Called on Space-down (or after typed
    /// <c>/record</c>) to make room for streaming transcript deltas.
    /// </summary>
    void OnRecordingStarted();

    /// <summary>
    /// Surface one streaming transcription event into the dim-grey
    /// transcript slot. Implementations should accept both cumulative
    /// snapshots and incremental token deltas so callers do not need to know
    /// which convention the active speech model uses.
    /// </summary>
    void RenderTranscriptEvent(string text, bool isFinal);

    /// <summary>
    /// Surface a normalized transcription event. Implementations that only
    /// render text may use the compatibility default, while stateful
    /// renderers use the segment identity and aggregate marker to replace
    /// mutable hypotheses safely.
    /// </summary>
    void RenderTranscriptEvent(TranscriptionEvent transcriptionEvent)
    {
        ArgumentNullException.ThrowIfNull(transcriptionEvent);
        RenderTranscriptEvent(transcriptionEvent.Text, transcriptionEvent.IsFinal);
    }

    /// <summary>
    /// The pump has drained. Rewrite the just-finished line in default
    /// colour with the cyan chevron preserved, mirroring
    /// <c>SpectreChatInputReader.ReRenderSubmittedPrompt</c>.
    /// </summary>
    void OnRecordingStopped();

    /// <summary>
    /// Echo a typed character at the cursor (erasing the placeholder on
    /// the first character). Used while assembling slash commands and while
    /// editing finalized voice prompts.
    /// </summary>
    void RenderTypedChar(char c);

    /// <summary>Erase one character to the left of the cursor.</summary>
    void RenderBackspace();

    /// <summary>
    /// Drop the cursor to a new line after the user submits a typed
    /// input line (the Enter key in slash-command mode). Without this
    /// any subsequent <c>RenderInfo</c> / <c>RenderError</c> / animator
    /// frame would land on the same line as the typed input — e.g.
    /// <c>❯ /exit&lt;cursor&gt;</c> followed by a status banner. Mirrors
    /// the <c>Console.WriteLine</c> emitted by
    /// <c>SpectreChatInputReader</c> after Enter.
    /// </summary>
    void OnInputSubmitted();

    /// <summary>Finish any active input line before an error or session exit.</summary>
    void EndInput() { }

    /// <summary>
    /// Append a finished transcript line in default colour. Used by
    /// <c>/add &lt;file&gt;</c> where the source is a file rather than a
    /// live recording — there's no held-Space phase and no in-place
    /// repaint to perform.
    /// </summary>
    void RenderTranscribedLine(string text);

    /// <summary>Drop every line rendered so far (the <c>/clear</c> path).</summary>
    void Clear();

    /// <summary>
    /// The most recently completed (post-stop) transcript text, or
    /// <see langword="null"/> when no recording or <c>/add</c> has produced
    /// transcript yet. Snapshotted on <see cref="OnRecordingStopped"/> and
    /// on <see cref="RenderTranscribedLine"/> so post-processing slash
    /// commands (<c>/summarize</c>, <c>/ask</c>, <c>/copy</c>) can read a
    /// stable value without racing the in-progress accumulator. Cleared by
    /// <see cref="Clear"/>.
    /// </summary>
    string? LastFinalTranscript { get; }

    /// <summary>
    /// Begin the per-indicator coloured pulsing-dot animation in the
    /// in-place transcript slot. The first frame is painted synchronously
    /// so callers (and tests) see immediate visual feedback; subsequent
    /// frames are driven by a small background task. A second call
    /// replaces the prior indicator. Stopped automatically by the next
    /// <see cref="RenderTranscriptEvent"/> or by <see cref="StopIndicator"/>.
    /// </summary>
    void StartIndicator(TranscribeIndicator indicator);

    /// <summary>
    /// Stop the active indicator (if any). Safe to call when no indicator
    /// is running. Does not erase the last-painted frame — the next
    /// <see cref="RenderTranscriptEvent"/> or <see cref="OnRecordingStopped"/>
    /// overwrites it.
    /// </summary>
    void StopIndicator();
}

/// <summary>
/// Spectre.Console-backed <see cref="ITranscribeRenderer"/>. Honors
/// <c>FOUNDRYLOCAL_NO_COLOR</c> via <see cref="Foundry.Cli.Output.AnsiConsoleFactory"/>.
/// Cursor / erase manipulation goes through <see cref="IAnsiConsole.Cursor"/>
/// so the testing console (Spectre.Console.Testing) sees the same intent
/// the real terminal does.
/// </summary>
/// <remarks>
/// All public methods are thread-safe: every entry point takes
/// <c>_renderLock</c> so the background event-pump task (which calls
/// <see cref="RenderTranscriptUpdate"/>) cannot interleave cursor moves
/// with the input loop's <see cref="RenderTypedChar"/> /
/// <see cref="OnRecordingStopped"/> / <see cref="RenderPromptBar"/> calls.
/// Without this lock concurrent cursor manipulation produced lost
/// finalization and visual artifacts during a recording.
/// </remarks>
internal sealed class SpectreTranscribeRenderer : ITranscribeRenderer
{
    private static readonly Color FrameColor = new(0x06, 0xB6, 0xD4);
    /// <summary>
    /// Coral-peach (rgb(255,164,128)) — the colour used for the
    /// "Recording" indicator. Warm, calm, and easy to distinguish from
    /// the cyan prompt chrome.
    /// </summary>
    internal const string RecordingColorHex = "#FFA480";

    /// <summary>
    /// Sage-green (rgb(211,226,175)) — the colour used for the
    /// "Transcribing" indicator. Visually distinct from the recording
    /// colour so the recording → transcribing transition reads as a
    /// state change, not just a relabel.
    /// </summary>
    internal const string TranscribingColorHex = "#D3E2AF";

    /// <summary>
    /// Default coalescing window for live transcript repaints. Live ASR
    /// emits "best guess so far" deltas in tight bursts (often &lt;20 ms
    /// apart). Painting every event makes the cursor hop and partial
    /// words flash. 80 ms ≈ 12 fps — slow enough to look stable, fast
    /// enough that the user perceives the transcript as live. The final
    /// frame is always force-painted on stop so no text is lost.
    /// </summary>
    internal const int DefaultDebounceMs = 80;

    /// <summary>
    /// Indicator paint cadence — 5 Hz so the breathing dots feel alive
    /// without being distracting. Matches the user-spec frame rate.
    /// </summary>
    private const int IndicatorTickMs = 200;

    /// <summary>
    /// Pulsing-dot animation frames. Three Unicode dots of increasing
    /// size form a "growing" half-cycle, then the same three reversed
    /// form a "shrinking" half-cycle. Each frame is exactly one display
    /// cell wide so the indicator never grows or shrinks horizontally
    /// and the in-place erase logic stays correct.
    /// </summary>
    internal static readonly string[] PulseFrames =
    [
        "\u00B7", // ·  middle dot — smallest
        "\u2022", // •  bullet
        "\u25CF", // ●  black circle — largest
        "\u25CF",
        "\u2022",
        "\u00B7",
    ];

    private readonly IAnsiConsole _console;
    private readonly object _renderLock = new();
    private readonly int _debounceMs;
    private readonly bool _promoteTranscriptOnStop;
    private readonly bool _appendInterimDeltas;
    private readonly bool _stayOnLineAfterStop;

    // Layout state for the active prompt-bar line.
    private bool _placeholderShown;
    private bool _inputLineOpen;
    private string _activePlaceholder = string.Empty;
    // Number of visible chars currently rendered for the in-progress
    // transcript. On every RenderTranscriptUpdate we erase exactly this
    // many cells before writing the replacement text. Multi-line wrap
    // caveat: if the previous render's character count exceeded the
    // terminal width and wrapped, the in-place erase only clears the
    // current row; the wrapped tail remains until the next newline.
    // Accepted for v1 — the streaming UX assumes utterances short
    // enough to fit on a single visual row.
    private int _renderedChars;
    private int _typedChars;        // visible chars typed since the placeholder was erased
    private bool _recording;
    // Reuse the last painted immutable snapshot for comparisons and promotion.
    private string _activeTranscript = string.Empty;
    private readonly StringBuilder _editablePrompt = new();

    // Streaming-ASR state model shared with the collecting renderer. It
    // accepts both cumulative snapshots and incremental token deltas.
    private readonly TranscriptAccumulator _transcript = new();

    // Snapshot of the most recently completed transcript. Set on
    // OnRecordingStopped (after promotion to default colour) and on
    // RenderTranscribedLine (the file-transcribe path). Surviving across
    // the next OnRecordingStarted reset is the whole point — post-
    // processing slash commands need a stable read while a new utterance
    // may already be streaming into _transcript.
    private string? _lastFinalTranscript;
    public string? LastFinalTranscript
    {
        get { lock (_renderLock) { return _lastFinalTranscript; } }
    }

    // Materialize a pending transcript only when painting, not on every
    // callback in a debounced burst.
    private bool _hasPendingTranscript;
    private long _lastPaintTimestampMs;
    private bool _cursorHidden;

    // Indicator animator state. _animatorCts is the cancellation source
    // for the background paint loop; _animatorTask is the loop itself.
    // Tracked so StartIndicator can replace a prior indicator and so
    // RenderTranscriptUpdate / Stop can tear it down before painting.
    private CancellationTokenSource? _animatorCts;
    private Task? _animatorTask;

    public SpectreTranscribeRenderer(IAnsiConsole console)
        : this(console, DefaultDebounceMs, promoteTranscriptOnStop: true)
    {
    }

    /// <summary>
    /// Test seam: pass <c>debounceMs = 0</c> to disable coalescing so unit
    /// tests see every <see cref="RenderTranscriptUpdate"/> reach the
    /// console immediately.
    /// </summary>
    internal SpectreTranscribeRenderer(
        IAnsiConsole console,
        int debounceMs,
        bool promoteTranscriptOnStop = true,
        bool appendInterimDeltas = true,
        bool stayOnLineAfterStop = false)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentOutOfRangeException.ThrowIfNegative(debounceMs);
        _console = console;
        _debounceMs = debounceMs;
        _promoteTranscriptOnStop = promoteTranscriptOnStop;
        _appendInterimDeltas = appendInterimDeltas;
        _stayOnLineAfterStop = stayOnLineAfterStop;
    }

    public void RenderPromptBar(bool spaceHoldSupported, bool micSupported = true)
    {
        lock (_renderLock)
        {
            // Defensive: never paint a fresh prompt bar on top of an in-progress
            // recording. The session always pairs OnRecordingStopped with the
            // following RenderPromptBar; if that contract is ever broken we'd
            // rather drop the redundant bar than stomp on the live transcript.
            if (_recording)
            {
                return;
            }

            // Cyan rule separator above the input area — same divider as chat.
            _console.Write(new Rule { Style = new Style(FrameColor) });

            _activePlaceholder = TranscribeInputUx.PlaceholderFor(spaceHoldSupported, micSupported);
            _console.Markup($"[{ChatInputUx.PromptHex}]{ChatInputUx.PromptGlyph}[/] ");
            _console.Markup($"[{ChatInputUx.DimHex}]{Markup.Escape(_activePlaceholder)}[/]");
            TryMoveCursorLeft(_activePlaceholder.Length);

            _placeholderShown = true;
            _inputLineOpen = true;
            _renderedChars = 0;
            _typedChars = 0;
            _recording = false;
            _editablePrompt.Clear();
        }
    }

    public void OnRecordingStarted()
    {
        lock (_renderLock)
        {
            ErasePlaceholderIfShown();
            _recording = true;
            _renderedChars = 0;
            _activeTranscript = string.Empty;
            _editablePrompt.Clear();
            _transcript.Reset();
            _hasPendingTranscript = false;
            _lastPaintTimestampMs = 0;
            TryHideCursor();
        }
    }

    public void RenderTranscriptEvent(string text, bool isFinal)
    {
        lock (_renderLock)
        {
            _transcript.AddEvent(text, isFinal, _appendInterimDeltas);
            RenderTranscriptUpdateLocked();
        }
    }

    public void RenderTranscriptEvent(TranscriptionEvent transcriptionEvent)
    {
        ArgumentNullException.ThrowIfNull(transcriptionEvent);

        lock (_renderLock)
        {
            _transcript.AddEvent(transcriptionEvent);
            RenderTranscriptUpdateLocked();
        }
    }

    private void RenderTranscriptUpdateLocked()
    {
        // Stop the indicator before repainting the shared transcript slot.
        StopAnimatorLocked();

        _hasPendingTranscript = true;
        var nowMs = NowMs();
        if (_debounceMs > 0 && _renderedChars > 0 && nowMs - _lastPaintTimestampMs < _debounceMs)
        {
            return;
        }

        FlushPendingTranscriptLocked();
    }

    /// <summary>
    /// Paints the pending transcript snapshot. Caller must
    /// hold <see cref="_renderLock"/>.
    /// </summary>
    private void FlushPendingTranscriptLocked()
    {
        if (!_hasPendingTranscript)
        {
            return;
        }

        var text = _transcript.VisibleText;
        if (!_placeholderShown && _renderedChars == text.Length &&
            string.Equals(text, _activeTranscript, StringComparison.Ordinal))
        {
            _hasPendingTranscript = false;
            return;
        }
        var prior = _activeTranscript;
        var availableWidth = AvailableTranscriptWidth();

        // Wrap-safe path. ANSI cursor moves cannot cross line boundaries —
        // once the visible transcript exceeds one terminal row, the
        // erase-in-place path leaves the wrapped tail behind and the new
        // paint duplicates content. To keep long utterances readable we
        // detect wrap and switch to streaming-append mode for the
        // remainder of this recording: we only emit the delta beyond what
        // we've already painted. ASR streams are usually cumulative so
        // this is the common case; on the rare non-extending update we
        // drop down to a fresh line and re-emit the full text rather
        // than trying (and failing) to erase across rows.
        var willWrap = text.Length >= availableWidth;
        var priorWrapped = prior.Length >= availableWidth;
        if (willWrap || priorWrapped)
        {
            ErasePlaceholderIfShown();

            if (text.StartsWith(prior, StringComparison.Ordinal))
            {
                var delta = text[prior.Length..];
                if (delta.Length > 0)
                {
                    _console.Markup($"[{ChatInputUx.DimHex}]{Markup.Escape(delta)}[/]");
                }
            }
            else
            {
                // Non-extending correction once we've wrapped — give up
                // on in-place repaint and start a new line. The wrapped
                // tail above stays as-is (best-effort); the user sees a
                // duplicated suffix but never disappearing text.
                _console.WriteLine();
                _console.Markup($"[{ChatInputUx.PromptHex}]{ChatInputUx.PromptGlyph}[/] ");
                if (text.Length > 0)
                {
                    _console.Markup($"[{ChatInputUx.DimHex}]{Markup.Escape(text)}[/]");
                }
            }

            _activeTranscript = text;
            _renderedChars = text.Length;
            _hasPendingTranscript = false;
            _lastPaintTimestampMs = NowMs();
            return;
        }

        // Single-line path: erase the previous render in place, walk
        // back, and repaint the full text. Must not touch the cyan
        // chevron column.
        if (_renderedChars > 0)
        {
            TryMoveCursorLeft(_renderedChars);
            _console.Write(new string(' ', _renderedChars));
            TryMoveCursorLeft(_renderedChars);
        }

        ErasePlaceholderIfShown();

        if (text.Length > 0)
        {
            _console.Markup($"[{ChatInputUx.DimHex}]{Markup.Escape(text)}[/]");
        }

        _activeTranscript = text;
        _renderedChars = text.Length;
        _hasPendingTranscript = false;
        _lastPaintTimestampMs = NowMs();
    }

    /// <summary>
    /// Width available for the in-place transcript on a single row:
    /// terminal width minus the two-cell chevron prefix (`❯ `). Falls back
    /// to a generous default when the console reports a non-positive
    /// width (some redirected/headless consoles do).
    /// </summary>
    private int AvailableTranscriptWidth()
    {
        var width = _console.Profile.Width;
        if (width <= 0)
        {
            // No reliable wrap point — assume a wide row so callers stick
            // to the single-line erase path. Tests that capture into a
            // TestConsole set Width explicitly.
            return int.MaxValue;
        }
        // Reserve two cells for the chevron `❯ ` plus one safety cell so
        // we switch to delta-append BEFORE the terminal wraps; once the
        // terminal has actually wrapped, the cursor is already on the
        // wrong row and our erase math no longer holds.
        return Math.Max(1, width - 3);
    }

    public void OnRecordingStopped()
    {
        lock (_renderLock)
        {
            if (!_recording)
            {
                return;
            }

            _recording = false;

            // Tear down any indicator before we touch the slot.
            StopAnimatorLocked();

            // Force-paint the most recent transcript so the user sees the
            // final frame even if it arrived inside the debounce window.
            if (_hasPendingTranscript && !string.Equals(_transcript.VisibleText, _activeTranscript, StringComparison.Ordinal))
            {
                FlushPendingTranscriptLocked();
            }
            else
            {
                _hasPendingTranscript = false;
            }

            try
            {
                // Empty turn (Space pressed and released without any events arriving):
                // there is nothing to repaint and nothing to wipe. Just drop down to
                // a fresh line so the next prompt bar lands cleanly. Crucially we do
                // NOT pad the row with spaces here — that would erase the cyan
                // chevron painted by RenderPromptBar.
                if (_activeTranscript.Length == 0)
                {
                    if (_stayOnLineAfterStop)
                    {
                        _renderedChars = 0;
                        _typedChars = 0;
                        return;
                    }

                    _console.WriteLine();
                    _inputLineOpen = false;
                    _renderedChars = 0;
                    return;
                }

                // Promote the dim-grey transcript to default colour, in place. We
                // move the cursor LEFT only by the number of visible chars
                // currently rendered (NOT short.MaxValue — that would also walk
                // over the cyan chevron `❯ ` written by RenderPromptBar). Then we
                // overwrite that exact span with spaces, walk back again, and
                // reprint the accumulated transcript with no markup colour so the
                // terminal renders it in the default foreground.
                var transcript = _activeTranscript;
                // Snapshot the just-completed transcript for post-processing
                // commands (/summarize, /ask, /copy). Only overwrite when
                // non-empty so a no-op stop doesn't clobber the previous
                // utterance's snapshot.
                var trimmedFinal = transcript.Trim();
                if (trimmedFinal.Length > 0)
                {
                    _lastFinalTranscript = trimmedFinal;
                }
                try
                {
                    if (_promoteTranscriptOnStop)
                    {
                        var availableWidth = AvailableTranscriptWidth();
                        if (transcript.Length < availableWidth)
                        {
                            // Single-row in-place promotion: erase the
                            // dim-grey span and reprint in default colour.
                            TryMoveCursorLeft(_renderedChars);
                            _console.Write(new string(' ', _renderedChars));
                            TryMoveCursorLeft(_renderedChars);
                            _console.Write(transcript);
                        }
                        else if (TryMoveToWrappedTranscriptStartLocked(_renderedChars))
                        {
                            // Wrapped: cursor is now back at column 0 of
                            // the original chevron row. Reprint the same
                            // text over the dim-grey streaming text in
                            // default colour. Do NOT clear + reflow the
                            // whole block first; doing so can shift visual
                            // wraps by a row on terminals with pending-wrap
                            // behaviour.
                            _console.Markup($"[{ChatInputUx.PromptHex}]{ChatInputUx.PromptGlyph}[/] ");
                            _console.Write(transcript);
                        }
                        // If neither path worked (no width / cursor
                        // manipulation unsupported), the dim transcript
                        // stays on screen — best-effort.
                    }
                    if (_stayOnLineAfterStop)
                    {
                        _typedChars = transcript.Length;
                        _editablePrompt.Clear();
                        _editablePrompt.Append(transcript);
                        _activeTranscript = string.Empty;
                        _renderedChars = 0;
                        return;
                    }

                    _console.WriteLine();
                    _inputLineOpen = false;
                }
                catch
                {
                    // Best-effort cosmetic: if cursor manipulation fails, the dim
                    // text remains on screen and we still drop down to a fresh
                    // line so the next prompt bar is visually separated.
                    _console.WriteLine();
                    _inputLineOpen = false;
                }

                _activeTranscript = string.Empty;
                _renderedChars = 0;
            }
            finally
            {
                TryShowCursor();
            }
        }
    }

    public void RenderTypedChar(char c)
    {
        lock (_renderLock)
        {
            if (char.IsControl(c))
            {
                return;
            }
            ErasePlaceholderIfShown();
            _console.Write(c.ToString());
            _typedChars++;
            if (_stayOnLineAfterStop)
            {
                _editablePrompt.Append(c);
            }
        }
    }

    public void RenderBackspace()
    {
        lock (_renderLock)
        {
            if (_typedChars <= 0)
            {
                return;
            }

            _typedChars--;
            if (_stayOnLineAfterStop && _editablePrompt.Length > 0)
            {
                _editablePrompt.Length--;
            }
            try
            {
                _console.Cursor.MoveLeft(1);
                _console.Write(" ");
                _console.Cursor.MoveLeft(1);
            }
            catch
            {
                // Best-effort.
            }
        }
    }

    public void OnInputSubmitted()
    {
        lock (_renderLock)
        {
            if (_stayOnLineAfterStop && _editablePrompt.Length > 0)
            {
                try
                {
                    TryMoveCursorLeft(_typedChars);
                    _console.Write(new string(' ', _typedChars));
                    TryMoveCursorLeft(_typedChars);
                    _console.Markup($"[{ChatInputUx.DimHex}]{Markup.Escape(_editablePrompt.ToString())}[/]");
                }
                catch
                {
                    // Best-effort cosmetic: still drop to a clean line below.
                }
            }

            // Drop down so the next renderer call (RenderPromptBar,
            // RenderInfo, animator frame, etc.) starts on a clean line
            // rather than continuing the typed input row. Reset the
            // typed-input bookkeeping so the next prompt bar lays out
            // correctly.
            try
            {
                _console.WriteLine();
            }
            finally
            {
                _typedChars = 0;
                _editablePrompt.Clear();
                _placeholderShown = false;
                _inputLineOpen = false;
            }
        }
    }

    public void EndInput()
    {
        lock (_renderLock)
        {
            OnRecordingStopped();
            StopAnimatorLocked();
            if (_inputLineOpen)
            {
                ErasePlaceholderIfShown();
                _console.WriteLine();
                _inputLineOpen = false;
            }
            _typedChars = 0;
            _renderedChars = 0;
            _editablePrompt.Clear();
            TryShowCursor();
        }
    }

    public void RenderTranscribedLine(string text)
    {
        lock (_renderLock)
        {
            // If we're sitting on a prompt-bar line, drop down before printing.
            if (_placeholderShown || _typedChars > 0 || _renderedChars > 0)
            {
                _console.WriteLine();
                _placeholderShown = false;
            }
            var line = text ?? string.Empty;
            _console.WriteLine(line);
            _inputLineOpen = false;
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
            {
                _lastFinalTranscript = trimmed;
            }
        }
    }

    public void Clear()
    {
        lock (_renderLock)
        {
            StopAnimatorLocked();
            _console.Clear();
            _placeholderShown = false;
            _inputLineOpen = false;
            _activePlaceholder = string.Empty;
            _renderedChars = 0;
            _typedChars = 0;
            _recording = false;
            _activeTranscript = string.Empty;
            _editablePrompt.Clear();
            _transcript.Reset();
            _hasPendingTranscript = false;
            _lastPaintTimestampMs = 0;
            _lastFinalTranscript = null;
        }
    }

    public void StartIndicator(TranscribeIndicator indicator)
    {
        // Paint the first frame synchronously inside the lock so the
        // user (and tests) see immediate feedback. Then spin a small
        // background task to advance subsequent frames at IndicatorTickMs.
        CancellationTokenSource cts;
        lock (_renderLock)
        {
            StopAnimatorLocked();
            cts = new CancellationTokenSource();
            _animatorCts = cts;
            // Frame 0 paint — do it here so the slot is populated before
            // we yield to the scheduler.
            PaintIndicatorFrameLocked(indicator, frame: 0);
        }

        // Defer scheduling until the lock is released. Async loop closes
        // over `cts` so a subsequent StartIndicator that swaps _animatorCts
        // doesn't kill the wrong loop on cancel.
        _animatorTask = Task.Run(() => RunAnimatorAsync(indicator, cts), cts.Token);
    }

    public void StopIndicator()
    {
        Task? toAwait;
        lock (_renderLock)
        {
            toAwait = _animatorTask;
            StopAnimatorLocked();
        }
        // Best-effort drain so a subsequent paint isn't racing the
        // background loop's last frame. Swallow OCE — the animator was
        // explicitly cancelled.
        if (toAwait is not null)
        {
            try { toAwait.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            catch (AggregateException) { }
        }
    }

    private async Task RunAnimatorAsync(TranscribeIndicator indicator, CancellationTokenSource cts)
    {
        var frame = 1;
        try
        {
            while (!cts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(IndicatorTickMs, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                lock (_renderLock)
                {
                    if (cts.IsCancellationRequested || _animatorCts != cts)
                    {
                        return;
                    }
                    PaintIndicatorFrameLocked(indicator, frame);
                }
                frame++;
            }
        }
        catch
        {
            // Cosmetic only — never let the animator escalate.
        }
    }

    /// <summary>
    /// Paints one frame of the indicator into the in-place transcript
    /// slot. Caller must hold <see cref="_renderLock"/>.
    /// </summary>
    private void PaintIndicatorFrameLocked(TranscribeIndicator indicator, int frame)
    {
        var pulse = PulseFrames[frame % PulseFrames.Length];
        string text = indicator switch
        {
            TranscribeIndicator.Recording => $"{pulse} Recording",
            TranscribeIndicator.Transcribing => $"{pulse} Transcribing",
            _ => string.Empty,
        };

        if (_renderedChars > 0)
        {
            TryMoveCursorLeft(_renderedChars);
            _console.Write(new string(' ', _renderedChars));
            TryMoveCursorLeft(_renderedChars);
        }

        ErasePlaceholderIfShown();

        if (text.Length > 0)
        {
            _console.Markup($"[{ColourFor(indicator)}]{Markup.Escape(text)}[/]");
        }

        // Track painted width so the next frame's erase covers exactly
        // the right span — and so a subsequent transcript update wipes
        // the indicator before painting transcript text.
        _renderedChars = text.Length;
        _activeTranscript = string.Empty;
    }

    private static string ColourFor(TranscribeIndicator indicator) => indicator switch
    {
        TranscribeIndicator.Recording => RecordingColorHex,
        TranscribeIndicator.Transcribing => TranscribingColorHex,
        _ => ChatInputUx.DimHex,
    };

    /// <summary>
    /// Idempotent animator teardown. Caller must hold <see cref="_renderLock"/>.
    /// Does NOT await the task — that would deadlock the lock; callers
    /// that need a clean drain (e.g. <see cref="StopIndicator"/>) await
    /// outside the lock.
    /// </summary>
    private void StopAnimatorLocked()
    {
        var cts = _animatorCts;
        _animatorCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            cts.Dispose();
        }
    }

    private void ErasePlaceholderIfShown()
    {
        if (!_placeholderShown)
        {
            return;
        }

        _console.Write(new string(' ', _activePlaceholder.Length));
        TryMoveCursorLeft(_activePlaceholder.Length);
        _placeholderShown = false;
    }

    private void TryMoveCursorLeft(int n)
    {
        if (n <= 0)
        {
            return;
        }
        try
        {
            _console.Cursor.MoveLeft(n);
        }
        catch
        {
            // Best-effort: dumb terminals will just leave the cursor in
            // place; the placeholder visually remains until the next
            // newline overwrites it.
        }
    }

    /// <summary>
    /// Wrap-safe reposition used by <see cref="OnRecordingStopped"/> when
    /// the dim transcript has wrapped across multiple rows. Walks the
    /// cursor up to the row that contains the chevron and returns to
    /// column 0. Returns <see langword="true"/> on success — the caller
    /// can then overwrite the existing dim-grey text with the same text
    /// in default colour.
    /// </summary>
    /// <remarks>
    /// We can't use <see cref="TryMoveCursorLeft"/> here because terminals
    /// clamp horizontal cursor moves to the current row. We also avoid
    /// clearing the wrapped block before repainting: terminal pending-wrap
    /// behaviour can otherwise make the default-colour repaint appear to
    /// introduce different visual line breaks from the dim streaming text.
    /// </remarks>
    private bool TryMoveToWrappedTranscriptStartLocked(int rendered)
    {
        const int chevronCells = 2; // "❯ " — keep in sync with RenderPromptBar.
        var width = _console.Profile.Width;
        if (width <= 0 || rendered <= 0)
        {
            return false;
        }
        var totalCells = chevronCells + rendered;
        // 0-based row index of the cursor relative to the chevron row,
        // assuming the cursor sits just past the last painted cell. Use
        // totalCells / width (not (totalCells - 1) / width) so an exact
        // right-edge hit returns to the original row even on terminals
        // that immediately wrap after the final cell is written.
        var cursorRowOffset = totalCells / width;
        try
        {
            if (cursorRowOffset > 0)
            {
                _console.Cursor.MoveUp(cursorRowOffset);
            }
            // \r → column 0, preserving all wrapped rows so the next write
            // overlays the existing streaming layout instead of reflowing it.
            _console.Write("\r");
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void TryHideCursor()
    {
        if (_cursorHidden) return;
        try
        {
            _console.Cursor.Show(false);
            _cursorHidden = true;
        }
        catch
        {
            // Best-effort — TestConsole's cursor may no-op; dumb terminals
            // ignore the escape sequence. The hop-cursor artifact only
            // affects real ANSI terminals so this is the only place the
            // hide actually matters.
        }
    }

    private void TryShowCursor()
    {
        if (!_cursorHidden) return;
        try
        {
            _console.Cursor.Show(true);
        }
        catch
        {
            // Best-effort — see TryHideCursor.
        }
        _cursorHidden = false;
    }

    private static long NowMs() => Environment.TickCount64;
}
