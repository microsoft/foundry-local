// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Chat.Slash;

/// <summary>
/// One slash command (e.g. <c>/help</c>) dispatched from the chat input loop.
/// Implementations are constructed once per chat session and may hold session
/// state — <see cref="ChatSessionContext"/> exposes the conversation, console,
/// and the ambient cancellation token.
/// </summary>
public interface IChatSlashCommand
{
    /// <summary>Primary command name without the leading slash (e.g. <c>"help"</c>).</summary>
    string Name { get; }

    /// <summary>
    /// Display-only invocation syntax shown by <c>/help</c>. Parsing continues
    /// to use <see cref="Name"/> and <see cref="Aliases"/>.
    /// </summary>
    string Usage => "/" + Name;

    /// <summary>Aliases without the leading slash (e.g. <c>"?"</c>, <c>"quit"</c>).</summary>
    IReadOnlyList<string> Aliases { get; }

    /// <summary>One-line description shown by <c>/help</c>.</summary>
    string Description { get; }

    /// <summary>
    /// Executes the command. <paramref name="argument"/> is the raw text after
    /// the command name with leading whitespace trimmed (empty when none).
    /// Implementations should never throw for ordinary user errors — render
    /// a friendly message via <see cref="ChatSessionContext.Renderer"/> and
    /// return <see cref="SlashResult.Continue"/>.
    /// </summary>
    Task<SlashResult> ExecuteAsync(
        ChatSessionContext context,
        string argument,
        CancellationToken cancellationToken);
}
