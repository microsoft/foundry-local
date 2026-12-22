// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Transcribe.Slash;

/// <summary>
/// One slash command (e.g. <c>/help</c>) dispatched from the transcribe
/// input loop. Parallel to
/// <see cref="Foundry.Cli.Commands.Chat.Slash.IChatSlashCommand"/> but
/// bound to <see cref="TranscribeSessionContext"/> instead of the
/// chat-specific session context.
/// </summary>
public interface ITranscribeSlashCommand
{
    /// <summary>Primary command name without the leading slash (e.g. <c>"help"</c>).</summary>
    string Name { get; }

    /// <summary>Aliases without the leading slash.</summary>
    IReadOnlyList<string> Aliases { get; }

    /// <summary>One-line description shown by <c>/help</c>.</summary>
    string Description { get; }

    /// <summary>
    /// Executes the command. <paramref name="argument"/> is the raw text
    /// after the command name with leading whitespace trimmed (empty when
    /// none). Implementations should never throw for ordinary user errors
    /// — render a friendly message via
    /// <see cref="TranscribeSessionContext.StatusRenderer"/> and return
    /// <see cref="TranscribeSlashResult.Continue"/>.
    /// </summary>
    Task<TranscribeSlashResult> ExecuteAsync(
        TranscribeSessionContext context,
        string argument,
        CancellationToken cancellationToken);
}
