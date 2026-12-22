// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Platform;

namespace Foundry.Cli.Commands.Transcribe.Slash;

/// <summary>
/// <c>/copy</c> — copies the most recent post-processing output
/// (<c>/summarize</c> or <c>/ask</c>) to the clipboard, falling back to
/// the most recent finalized transcript when no model output exists yet.
/// Mirrors <see cref="Foundry.Cli.Commands.Chat.Slash.CopySlashCommand"/>.
/// </summary>
internal sealed class CopySlashCommand : ITranscribeSlashCommand
{
    private readonly Action<string>? _copyToClipboard;

    public CopySlashCommand(Action<string>? copyToClipboard)
    {
        _copyToClipboard = copyToClipboard;
    }

    public string Name => "copy";
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "Copy the latest model output (or transcript) to the clipboard.";

    public Task<TranscribeSlashResult> ExecuteAsync(
        TranscribeSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        // Prefer the most recent /summarize or /ask output; fall back to
        // the raw transcript when none exists yet. Source label gets
        // surfaced in the success message so the user knows what landed
        // on the clipboard.
        string? text;
        string source;
        if (!string.IsNullOrWhiteSpace(context.LastModelOutput)
            && string.Equals(
                context.LastModelOutputSourceTranscript,
                context.LastFinalTranscript,
                StringComparison.Ordinal))
        {
            text = context.LastModelOutput;
            source = "model output";
        }
        else if (!string.IsNullOrWhiteSpace(context.LastFinalTranscript))
        {
            text = context.LastFinalTranscript;
            source = "transcript";
        }
        else
        {
            context.StatusRenderer.RenderError(new FoundryException(
                ErrorCode.InvalidArgument,
                "Nothing to copy yet.",
                hint: TranscribeInputUx.EmptyTranscriptHint(context.MicSupported) + " Run /summarize after you have a transcript."));
            return Task.FromResult(TranscribeSlashResult.Continue);
        }

        if (_copyToClipboard is null)
        {
            context.StatusRenderer.RenderError(ClipboardErrors.Unavailable());
            return Task.FromResult(TranscribeSlashResult.Continue);
        }

        try
        {
            _copyToClipboard(text!);
            context.StatusRenderer.RenderSuccess($"Copied {source} to clipboard.");
        }
        catch (PlatformNotSupportedException ex)
        {
            context.StatusRenderer.RenderError(ClipboardErrors.Unavailable(ex));
        }
        catch (InvalidOperationException ex)
        {
            context.StatusRenderer.RenderError(new FoundryException(
                ErrorCode.InvalidArgument,
                ClipboardErrors.UnavailableMessage,
                ClipboardErrors.BuildHint(),
                ex));
        }

        return Task.FromResult(TranscribeSlashResult.Continue);
    }
}
