// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Transcribe.Slash;

/// <summary>
/// Outcome of a transcribe slash-command execution. Mirrors
/// <see cref="Foundry.Cli.Commands.Chat.Slash.SlashResult"/> so the loop
/// drives the same way as chat.
/// </summary>
public enum TranscribeSlashResult
{
    /// <summary>Render the input frame again.</summary>
    Continue = 0,

    /// <summary>Leave the transcribe session cleanly.</summary>
    Exit,
}
