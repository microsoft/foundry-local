// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Chat.Slash;

/// <summary>
/// <c>/exit</c> (alias <c>/quit</c>) — clean exit from the chat session.
/// </summary>
internal sealed class ExitSlashCommand : IChatSlashCommand
{
    public string Name => "exit";
    public IReadOnlyList<string> Aliases => new[] { "quit" };
    public string Description => "Leave the chat session.";

    public Task<SlashResult> ExecuteAsync(
        ChatSessionContext context,
        string argument,
        CancellationToken cancellationToken) =>
        Task.FromResult(SlashResult.Exit);
}
