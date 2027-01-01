// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Transcribe.Slash;

/// <summary>
/// <c>/record</c> — fallback "start recording" trigger for terminals that
/// can't surface key-up events (Space-hold path is unavailable). Toggles
/// the same <see cref="RecordingController"/> state machine as Space.
/// </summary>
internal sealed class RecordSlashCommand : ITranscribeSlashCommand
{
    public string Name => "record";
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "Start recording (use /stop to finish).";

    public Task<TranscribeSlashResult> ExecuteAsync(
        TranscribeSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var action = context.Controller.OnSlashRecord();
        switch (action)
        {
            case RecordingAction.StartRecording:
                context.StatusRenderer.RenderInfo("Recording... type /stop to finish.");
                break;
            case RecordingAction.FriendlyMessage:
                context.StatusRenderer.RenderInfo("Already recording — type /stop to finish.");
                break;
        }

        return Task.FromResult(TranscribeSlashResult.Continue);
    }
}
