// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Output;

namespace Foundry.Cli.Commands.Chat.Slash;

/// <summary>
/// <c>/help</c> (alias <c>/?</c>) — lists every registered slash command.
/// </summary>
internal sealed class HelpSlashCommand : IChatSlashCommand
{
    public string Name => "help";
    public IReadOnlyList<string> Aliases => new[] { "?" };
    public string Description => "Show available slash commands.";

    public Task<SlashResult> ExecuteAsync(
        ChatSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var rows = context.SlashCommands.Commands.Select(c => new HelpRow(
            c.Usage + (c.Aliases.Count > 0 ? " (alias /" + string.Join(", /", c.Aliases) + ")" : string.Empty),
            c.Description));

        var columns = new[]
        {
            new TableColumn<HelpRow>("Command", static r => r.CommandLabel),
            new TableColumn<HelpRow>("Description", static r => r.Description),
        };

        context.Renderer.RenderTable(rows, columns);
        return Task.FromResult(SlashResult.Continue);
    }

    private sealed record HelpRow(string CommandLabel, string Description);
}
