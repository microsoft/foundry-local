// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Transcribe.Slash;

/// <summary>
/// <c>/clear</c> — clears the rendered transcript area. Drops every
/// rendered line so the user can start a fresh transcript without
/// scrolling back through prior recordings.
/// </summary>
internal sealed class ClearSlashCommand : ITranscribeSlashCommand
{
    public string Name => "clear";
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "Clear the rendered transcript area.";

    public Task<TranscribeSlashResult> ExecuteAsync(
        TranscribeSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Renderer.Clear();
        context.ClearLastModelOutput();
        context.StatusRenderer.RenderInfo("Transcript cleared.");
        return Task.FromResult(TranscribeSlashResult.Continue);
    }
}
