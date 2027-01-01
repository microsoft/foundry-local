// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Transcribe.Slash;

/// <summary>
/// <c>/stop</c> — fallback "stop recording" trigger paired with
/// <see cref="RecordSlashCommand"/>. Toggles the recording state machine
/// and lets the live-session loop drain its final transcript.
/// </summary>
internal sealed class StopSlashCommand : ITranscribeSlashCommand
{
    public string Name => "stop";
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "Stop the in-flight recording and emit the final transcript.";

    public Task<TranscribeSlashResult> ExecuteAsync(
        TranscribeSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var action = context.Controller.OnSlashStop();
        switch (action)
        {
            case RecordingAction.StopRecording:
                context.StatusRenderer.RenderInfo("Stopping...");
                break;
            case RecordingAction.FriendlyMessage:
                context.StatusRenderer.RenderInfo("Not currently recording — type /record to start.");
                break;
        }

        return Task.FromResult(TranscribeSlashResult.Continue);
    }
}
