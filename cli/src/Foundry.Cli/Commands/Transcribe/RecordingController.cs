// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Transcribe;

/// <summary>State for the <see cref="RecordingController"/> state machine.</summary>
public enum RecordingState
{
    /// <summary>Waiting for Space-down, <c>/record</c>, or a typed slash command.</summary>
    Idle,

    /// <summary>Microphone capture and live transcription are in flight.</summary>
    Recording,
}

/// <summary>
/// Action the controller asks its host (the transcribe session loop) to
/// take after handling an input event. The controller never performs side
/// effects directly — the loop owns the audio pipeline and the renderer.
/// </summary>
public enum RecordingAction
{
    /// <summary>Nothing to do (e.g. Esc in <see cref="RecordingState.Idle"/>).</summary>
    None,

    /// <summary>Start the mic capture / live session pipeline.</summary>
    StartRecording,

    /// <summary>Signal the in-flight pipeline to drain to a final transcript.</summary>
    StopRecording,

    /// <summary>Cancel the in-flight pipeline and discard partial transcript.</summary>
    CancelRecording,

    /// <summary>Surface a "command was a no-op in the current state" hint.</summary>
    FriendlyMessage,

    /// <summary>Leave the transcribe session entirely.</summary>
    ExitSession,
}

/// <summary>
/// State machine that translates input events (Space-down/up, Esc, Ctrl+C,
/// <c>/record</c>, <c>/stop</c>) into <see cref="RecordingAction"/>s. Pure
/// — no I/O, no async — so it's exhaustively testable.
/// </summary>
/// <remarks>
/// Two states (<see cref="RecordingState.Idle"/> /
/// <see cref="RecordingState.Recording"/>). Esc and Ctrl+C are global:
/// in <c>Recording</c> they cancel and return to <c>Idle</c>; in <c>Idle</c>
/// Esc is a no-op (matches the chat REPL — Esc shouldn't tear down the
/// session) and Ctrl+C exits the session.
/// </remarks>
public sealed class RecordingController
{
    /// <summary>Current state.</summary>
    public RecordingState State { get; private set; } = RecordingState.Idle;

    /// <summary>
    /// Space pressed. Only meaningful when the active key reader supports
    /// key-up — otherwise <see cref="RecordSlashCommand"/> is the entry
    /// point. Returns <see cref="RecordingAction.StartRecording"/> on the
    /// transition <c>Idle → Recording</c>; no-op otherwise.
    /// </summary>
    public RecordingAction OnSpaceDown()
    {
        if (State == RecordingState.Idle)
        {
            State = RecordingState.Recording;
            return RecordingAction.StartRecording;
        }
        return RecordingAction.None;
    }

    /// <summary>
    /// Space released. Returns <see cref="RecordingAction.StopRecording"/>
    /// on the transition <c>Recording → Idle</c>; no-op otherwise.
    /// </summary>
    public RecordingAction OnSpaceUp()
    {
        if (State == RecordingState.Recording)
        {
            State = RecordingState.Idle;
            return RecordingAction.StopRecording;
        }
        return RecordingAction.None;
    }

    /// <summary>
    /// Esc — global cancel. In <see cref="RecordingState.Recording"/>
    /// returns <see cref="RecordingAction.CancelRecording"/> and reverts to
    /// <see cref="RecordingState.Idle"/>. In <see cref="RecordingState.Idle"/>
    /// it's a no-op (matches chat — Esc shouldn't accidentally exit).
    /// </summary>
    public RecordingAction OnEscape()
    {
        if (State == RecordingState.Recording)
        {
            State = RecordingState.Idle;
            return RecordingAction.CancelRecording;
        }
        return RecordingAction.None;
    }

    /// <summary>
    /// Ctrl+C — in <see cref="RecordingState.Recording"/> cancels the
    /// recording and stays in the session; in <see cref="RecordingState.Idle"/>
    /// exits the session entirely (consistent with chat).
    /// </summary>
    public RecordingAction OnCancel()
    {
        if (State == RecordingState.Recording)
        {
            State = RecordingState.Idle;
            return RecordingAction.CancelRecording;
        }
        return RecordingAction.ExitSession;
    }

    /// <summary>
    /// <c>/record</c> typed. Mirrors <see cref="OnSpaceDown"/> but returns
    /// <see cref="RecordingAction.FriendlyMessage"/> when already recording
    /// so the caller can render a hint instead of silently swallowing it.
    /// </summary>
    public RecordingAction OnSlashRecord()
    {
        if (State == RecordingState.Recording)
        {
            return RecordingAction.FriendlyMessage;
        }
        State = RecordingState.Recording;
        return RecordingAction.StartRecording;
    }

    /// <summary>
    /// <c>/stop</c> typed. Mirrors <see cref="OnSpaceUp"/> but returns
    /// <see cref="RecordingAction.FriendlyMessage"/> when not currently
    /// recording.
    /// </summary>
    public RecordingAction OnSlashStop()
    {
        if (State == RecordingState.Idle)
        {
            return RecordingAction.FriendlyMessage;
        }
        State = RecordingState.Idle;
        return RecordingAction.StopRecording;
    }

    /// <summary>
    /// Forces the controller back to <see cref="RecordingState.Idle"/>.
    /// Used by the loop's <c>finally</c> path so a thrown exception in the
    /// recording pipeline can never leave the controller stuck.
    /// </summary>
    public void ResetToIdle() => State = RecordingState.Idle;
}
