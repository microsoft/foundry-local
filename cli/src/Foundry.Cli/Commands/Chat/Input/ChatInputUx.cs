// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Chat.Input;

/// <summary>
/// Constants for the chat input UX. Centralised so the production reader
/// and the unit-test driver agree on the visible glyphs and palette.
/// </summary>
internal static class ChatInputUx
{
    /// <summary>The cyan chevron that prefixes the user's prompt line.</summary>
    public const string PromptGlyph = "❯";

    /// <summary>Ghost-text placeholder shown before the user starts typing.</summary>
    public const string PlaceholderText = "Type a message...";

    /// <summary>Highlight cyan — the speaker / framing colour.</summary>
    public const string PromptHex = "rgb(6,182,212)";

    /// <summary>Dim grey — used for the placeholder and the
    /// faded re-render of submitted prompts.</summary>
    public const string DimHex = "rgb(107,114,128)";
}
