// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Chat.Slash;

/// <summary>
/// Outcome of a slash-command execution. Drives the chat loop:
/// <list type="bullet">
///   <item><see cref="Continue"/> — render the input frame again.</item>
///   <item><see cref="Exit"/> — leave the chat session cleanly.</item>
///   <item><see cref="SubmitPrompt"/> — submit text through the normal chat turn path.</item>
/// </list>
/// </summary>
public readonly record struct SlashResult
{
    private SlashResult(SlashResultKind kind, string? prompt)
    {
        Kind = kind;
        Prompt = prompt;
    }

    public static SlashResult Continue { get; } = new(SlashResultKind.Continue, null);

    public static SlashResult Exit { get; } = new(SlashResultKind.Exit, null);

    public SlashResultKind Kind { get; }

    public string? Prompt { get; }

    public static SlashResult SubmitPrompt(string prompt)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        return new SlashResult(SlashResultKind.SubmitPrompt, prompt);
    }
}

public enum SlashResultKind
{
    Continue = 0,
    Exit,
    SubmitPrompt,
}
