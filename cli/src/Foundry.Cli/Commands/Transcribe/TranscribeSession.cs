// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics.CodeAnalysis;
using System.Text;
using Foundry.Cli.Commands.Transcribe.Input;
using Foundry.Cli.Commands.Transcribe.Slash;
using Foundry.Core.Errors;
using Foundry.Core.Platform.Audio;
using Foundry.Core.Sdk;

namespace Foundry.Cli.Commands.Transcribe;

/// <summary>
/// One <c>foundry transcribe</c> interactive session. Owns the input loop
/// and orchestrates the recording pipeline. The on-screen UX mirrors
/// <see cref="Foundry.Cli.Commands.Chat.Input.SpectreChatInputReader"/>:
/// each iteration paints a cyan rule + chevron + dim-grey placeholder; the
/// placeholder is erased the moment the user starts recording (Space-down
/// or typed <c>/record</c>) and dim-grey transcript deltas stream into
/// the line until release. There is no "● Recording..." status line — the
/// recording state is implicit in the cursor position and the dim-grey
/// transcript text growing on the prompt line.
/// </summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable",
    Justification = "_micBroker is created and disposed inside RunAsync's try/finally; the session does not outlive that scope, so a separate IDisposable contract on the session itself would be misleading.")]
internal sealed class TranscribeSession
{
    private readonly TranscribeSessionContext _context;
    private readonly IKeyEventReader _input;
    private readonly IMicrophoneCapture _mic;
    private readonly StringBuilder _typed = new();
    // Persistent mic + pre-roll. Created in RunAsync; the mic is opened
    // exactly once for the lifetime of the session and shared across
    // every record/stop cycle. See MicCaptureBroker for the rationale.
    private MicCaptureBroker? _micBroker;

    public TranscribeSession(
        TranscribeSessionContext context,
        IKeyEventReader input,
        IMicrophoneCapture mic)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(mic);
        _context = context;
        _input = input;
        _mic = mic;
    }

    /// <summary>
    /// Runs the input loop until the user exits or the supplied
    /// <paramref name="cancellationToken"/> fires. Returns the number of
    /// completed iterations — useful for tests.
    /// </summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var iterations = 0;
        var micSupported = _mic.IsSupported;
        var spaceHoldSupported = micSupported && _input.SupportsKeyUp;

        // Active recording task (if any). Owned by the loop so we can
        // wait on it cleanly when stop / cancel is signalled.
        Task? recordingTask = null;
        CancellationTokenSource? stopCts = null;
        CancellationTokenSource? abortCts = null;

        // Open the mic exactly once for the session and start the
        // pre-roll pump. The broker captures the most recent ~500 ms of
        // audio into a ring buffer; BeginRecording snapshots that ring
        // into the active recording sink so the user's first word isn't
        // clipped while the SDK live session opens. The OS "microphone
        // in use" indicator appears here, not on first Space-down.
        // Mic capture errors (no device, denied permission, unsupported
        // platform) are deferred to BeginRecording — the broker captures
        // the pump's first failure and surfaces it as a typed exception
        // when the user actually tries to record.
        _micBroker = new MicCaptureBroker(_mic, MicrophoneCaptureFormat.Pcm16kHz16BitMono, 100);
        _micBroker.Start(cancellationToken);

        // Paint the first prompt bar.
        RenderPromptBar();

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TranscribeKey key;
                try
                {
                    key = await _input.ReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (key.Kind == TranscribeKeyKind.Eof)
                {
                    break;
                }

                var action = await HandleKeyAsync(key, cancellationToken).ConfigureAwait(false);
                iterations++;

                switch (action)
                {
                    case RecordingAction.StartRecording:
                        // The placeholder erase + cursor-positioning lives
                        // in the renderer; the loop just kicks off the
                        // pipeline.
                        _context.Renderer.OnRecordingStarted();
                        var started = StartRecording(cancellationToken);
                        if (started is { } s)
                        {
                            (recordingTask, stopCts, abortCts) = s;
                        }
                        else
                        {
                            // Mic open failed; StartRecording already
                            // surfaced the diagnostic and reset the
                            // controller. Repaint a clean prompt so the
                            // user can try again or pick another command.
                            RenderPromptBar();
                        }
                        break;

                    case RecordingAction.StopRecording:
                        if (recordingTask is not null)
                        {
                            stopCts?.Cancel();
                            await SafeAwaitAsync(recordingTask).ConfigureAwait(false);
                            DisposeCts(ref stopCts, ref abortCts);
                            recordingTask = null;
                            _context.Renderer.OnRecordingStopped();
                            // Drop down to a fresh prompt for the next utterance.
                            RenderPromptBar();
                            _typed.Clear();
                        }
                        break;

                    case RecordingAction.CancelRecording:
                        if (recordingTask is not null)
                        {
                            abortCts?.Cancel();
                            await SafeAwaitAsync(recordingTask).ConfigureAwait(false);
                            DisposeCts(ref stopCts, ref abortCts);
                            recordingTask = null;
                            _context.Renderer.OnRecordingStopped();
                            _context.StatusRenderer.RenderInfo("Recording cancelled.");
                            RenderPromptBar();
                            _typed.Clear();
                        }
                        break;

                    case RecordingAction.ExitSession:
                        return iterations;
                }
            }
        }
        finally
        {
            try
            {
                // Defensive cleanup in case an exception punched through the loop.
                if (recordingTask is not null)
                {
                    abortCts?.Cancel();
                    await SafeAwaitAsync(recordingTask).ConfigureAwait(false);
                    DisposeCts(ref stopCts, ref abortCts);
                    _context.Controller.ResetToIdle();
                }

                // Tear down the persistent mic + pre-roll pump.
                if (_micBroker is not null)
                {
                    await _micBroker.DisposeAsync().ConfigureAwait(false);
                    _micBroker = null;
                }
            }
            finally
            {
                _context.Renderer.EndInput();
            }
        }

        return iterations;
    }

    /// <summary>
    /// Translates one key event into a <see cref="RecordingAction"/>. Slash
    /// commands run inline (the dispatcher is sync after the await) so the
    /// caller sees a single action per loop iteration.
    /// </summary>
    private async Task<RecordingAction> HandleKeyAsync(TranscribeKey key, CancellationToken ct)
    {
        switch (key.Kind)
        {
            case TranscribeKeyKind.SpaceDown:
                // Space is an overloaded key here: when the input bar is
                // empty, it's the push-to-talk trigger; when the user has
                // already started typing (e.g. a slash command like
                // `/ask refine the grammar`), it must be treated as a
                // literal space char so the command argument can contain
                // spaces. Without this guard, typing `/ask ...` triggers
                // a recording at the first space.
                if (_mic.IsSupported && _input.SupportsKeyUp && _typed.Length == 0)
                {
                    return _context.Controller.OnSpaceDown();
                }
                if (_typed.Length > 0)
                {
                    _typed.Append(' ');
                    _context.Renderer.RenderTypedChar(' ');
                }
                return RecordingAction.None;

            case TranscribeKeyKind.SpaceUp:
                return _mic.IsSupported ? _context.Controller.OnSpaceUp() : RecordingAction.None;

            case TranscribeKeyKind.Escape:
                return _context.Controller.OnEscape();

            case TranscribeKeyKind.Cancel:
                return _context.Controller.OnCancel();

            case TranscribeKeyKind.Backspace:
                if (_typed.Length > 0)
                {
                    _typed.Length--;
                    _context.Renderer.RenderBackspace();
                }
                return RecordingAction.None;

            case TranscribeKeyKind.Char:
                _typed.Append(key.KeyChar);
                _context.Renderer.RenderTypedChar(key.KeyChar);
                return RecordingAction.None;

            case TranscribeKeyKind.Enter:
                var line = _typed.ToString();
                _typed.Clear();
                if (string.IsNullOrWhiteSpace(line))
                {
                    return RecordingAction.None;
                }

                // Drop the cursor to a new line so the slash-command's
                // dispatched RenderInfo / RenderError / next prompt bar
                // doesn't continue on the typed-input row (e.g. the user
                // would otherwise see '❯ /exitnote: Transcribe session
                // ended.' on a single line). Mirrors the WriteLine that
                // SpectreChatInputReader emits after Enter.
                _context.Renderer.OnInputSubmitted();

                if (TranscribeSlashCommandRouter.IsSlashCommand(line))
                {
                    var stateBeforeDispatch = _context.Controller.State;
                    TranscribeSlashResult result;
                    try
                    {
                        result = await _context.SlashCommands.DispatchAsync(line, _context, ct).ConfigureAwait(false);
                    }
                    catch (FoundryException ex)
                    {
                        _context.StatusRenderer.RenderError(ex);
                        // Repaint the prompt so the user sees a clean
                        // input bar after the error.
                        RenderPromptBar();
                        return RecordingAction.None;
                    }

                    if (result == TranscribeSlashResult.Exit)
                    {
                        return RecordingAction.ExitSession;
                    }

                    // /record and /stop mutate the controller as a side
                    // effect of dispatch. Translate the actual state
                    // transition into the matching pipeline action; non-
                    // recording slash commands (/help, /clear, /add, etc.)
                    // must not restart or stop an in-flight recording.
                    var inferred = InferActionFromControllerTransition(stateBeforeDispatch, _context.Controller.State);
                    RenderPromptBar();
                    return inferred;
                }

                // Ignore non-slash text outside of slash commands — we
                // don't have a free-form input UX for transcribe. Repaint
                // the prompt bar so the user starts the next iteration
                // with a clean placeholder.
                RenderPromptBar();
                return RecordingAction.None;
        }

        return RecordingAction.None;
    }

    private void RenderPromptBar() =>
        _context.Renderer.RenderPromptBar(_mic.IsSupported && _input.SupportsKeyUp, _mic.IsSupported);

    /// <summary>
    /// /record and /stop manipulate the controller directly. Translate only
    /// true controller state transitions into pipeline actions so unrelated
    /// slash commands issued while recording don't restart the pipeline.
    /// </summary>
    private static RecordingAction InferActionFromControllerTransition(
        RecordingState before,
        RecordingState after)
    {
        if (before == RecordingState.Idle && after == RecordingState.Recording)
        {
            return RecordingAction.StartRecording;
        }

        if (before == RecordingState.Recording && after == RecordingState.Idle)
        {
            return RecordingAction.StopRecording;
        }

        return RecordingAction.None;
    }

    private (Task task, CancellationTokenSource stopCts, CancellationTokenSource abortCts)? StartRecording(
        CancellationToken outer)
    {
        var stopCts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        var abortCts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        // LiveSupported is resolved at session-construction time by
        // TranscribeCommandTree.RunTranscribeSessionAsync.
        var liveSupported = _context.LiveSupported;
        // _micBroker is initialized at the top of RunAsync. The
        // BeginRecording call snapshots the pre-roll ring and installs
        // the per-recording sink before we spawn the IPC work below, so
        // the recording task receives the leading audio in order.
        var broker = _micBroker
            ?? throw new InvalidOperationException("Microphone broker was not started.");
        IAsyncEnumerable<ReadOnlyMemory<byte>> chunks;
        try
        {
            chunks = broker.BeginRecording(abortCts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Mic pump failed (no device, denied permission, unsupported
            // platform). Surface the failure to the renderer/status sink
            // and reset the controller so the next Space-down can retry.
            stopCts.Dispose();
            abortCts.Dispose();
            _context.Controller.ResetToIdle();
            var classified = ex is FoundryException fe
                ? fe
                : new FoundryException(
                    ErrorCode.InvalidArgument,
                    $"Microphone is unavailable: {ex.Message}",
                    hint: "Check that a microphone is connected and that the app has microphone permission.",
                    innerException: ex);
            _context.Renderer.OnRecordingStopped();
            _context.StatusRenderer.RenderError(classified);
            return null;
        }
        var task = Task.Run(async () =>
        {
            try
            {
                if (liveSupported)
                {
                    await using var live = await _context.AudioService.OpenLiveSessionAsync(
                        _context.Model.Id, _context.Language, abortCts.Token).ConfigureAwait(false);
                    await RecordingPipeline.RunLiveAsync(
                        live, chunks, _context.Renderer, stopCts.Token, abortCts.Token).ConfigureAwait(false);
                }
                else
                {
                    await RecordingPipeline.RunFileAsync(
                        _context.AudioService,
                        _context.Model.Id,
                        _context.Language,
                        chunks,
                        _context.Renderer,
                        stopCts.Token,
                        abortCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Recording was cancelled; nothing to surface.
            }
            catch (Exception ex)
            {
                // Mid-recording failure — most commonly a mic pump failure
                // surfaced through the chunk stream's terminal exception
                // (the broker's failure-on-sink-completion path), or an
                // SDK/IPC failure during AppendAsync. Surface via the
                // status sink so the user sees a typed error rather than
                // an unhandled exception flowing out of SafeAwaitAsync.
                var classified = ex is FoundryException fe
                    ? fe
                    : new FoundryException(
                        ErrorCode.InvalidArgument,
                        $"Recording failed: {ex.Message}",
                        innerException: ex);
                _context.Renderer.EndInput();
                _context.StatusRenderer.RenderError(classified);
            }
            finally
            {
                // Always release the broker's active sink so the next
                // utterance can start cleanly — even if the pipeline
                // threw mid-stream.
                broker.EndRecording();
            }
        }, abortCts.Token);
        return (task, stopCts, abortCts);
    }

    private static async Task SafeAwaitAsync(Task t)
    {
        try
        {
            await t.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on cancel / abort paths.
        }
    }

    private static void DisposeCts(
        ref CancellationTokenSource? stopCts,
        ref CancellationTokenSource? abortCts)
    {
        stopCts?.Dispose();
        abortCts?.Dispose();
        stopCts = null;
        abortCts = null;
    }
}
