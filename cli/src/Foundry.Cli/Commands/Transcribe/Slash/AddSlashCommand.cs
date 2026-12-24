// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;

namespace Foundry.Cli.Commands.Transcribe.Slash;

/// <summary>
/// <c>/add &lt;path&gt;</c> — transcribes an audio file inline by calling
/// <see cref="Foundry.Core.Sdk.IAudioService.TranscribeFileAsync"/> and
/// printing the aggregated transcript. The path is
/// validated locally so the user gets a fast, typed error instead of an
/// opaque IPC failure.
/// </summary>
internal sealed class AddSlashCommand : ITranscribeSlashCommand
{
    private readonly Func<string, bool> _exists;

    public AddSlashCommand()
        : this(File.Exists)
    {
    }

    /// <summary>Test constructor — accepts a file-existence stub.</summary>
    public AddSlashCommand(Func<string, bool> exists)
    {
        ArgumentNullException.ThrowIfNull(exists);
        _exists = exists;
    }

    public string Name => "add";
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "Transcribe an audio file (e.g. /add notes.wav).";

    public async Task<TranscribeSlashResult> ExecuteAsync(
        TranscribeSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(argument))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "Usage: /add <path-to-audio-file>",
                hint: "Pass a path to an audio file (e.g. /add notes.wav).");
        }

        // Strip surrounding quotes — paste-from-Explorer paths often arrive
        // double-quoted on Windows.
        var path = argument.Trim().Trim('"');
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Invalid file path: {path}",
                innerException: ex);
        }

        if (!_exists(fullPath))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"File not found: {fullPath}");
        }

        // TranscribeFileAsync aggregates every chunk the SDK emits
        // (delta + final) so the displayed transcript is correct for
        // both whisper-style "final-only" models and other models that
        // emit incremental deltas without an explicit aggregate.
        var result = await context.AudioService.TranscribeFileAsync(
            context.Model.Id, fullPath, context.Language, cancellationToken).ConfigureAwait(false);

        if (!string.IsNullOrEmpty(result.Text))
        {
            context.Renderer.RenderTranscribedLine(result.Text);
        }

        context.StatusRenderer.RenderSuccess($"Transcribed '{Path.GetFileName(fullPath)}'.");
        return TranscribeSlashResult.Continue;
    }
}
