// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Chat.Markdown;

/// <summary>
/// Renders a finished assistant response as formatted markdown. Implementations
/// own the choice of parser and the colour palette; the chat loop just hands
/// over the full text after streaming completes.
/// </summary>
public interface IChatMarkdownRenderer
{
    /// <summary>
    /// Renders <paramref name="markdown"/> at the cursor's current position.
    /// Implementations should always emit a trailing newline so subsequent
    /// chat output starts on a fresh line.
    /// </summary>
    void Render(string markdown);
}
