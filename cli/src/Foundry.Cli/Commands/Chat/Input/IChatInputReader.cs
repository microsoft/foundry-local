// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Chat.Input;

/// <summary>
/// Reads one line of chat input. <c>null</c> signals EOF or "user wants to
/// leave" (Ctrl+D / Ctrl+Z). Implementations decorate the prompt with the
/// session's framing — a cyan rule above and a dim "Type a message..."
/// placeholder.
/// </summary>
public interface IChatInputReader
{
    /// <summary>
    /// Returns the next line of input, or <c>null</c> when stdin closes /
    /// the user signals EOF. Whitespace-only input is returned as the empty
    /// string so the caller can decide whether to skip it.
    /// </summary>
    Task<string?> ReadAsync(CancellationToken cancellationToken = default);
}
