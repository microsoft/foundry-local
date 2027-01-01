// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Output;

namespace Foundry.Cli.Commands.Transcribe.Slash;

/// <summary>
/// <c>/help</c> (alias <c>/?</c>) — lists every registered transcribe
/// slash command. Mirrors the chat-side <c>/help</c>.
/// </summary>
internal sealed class HelpSlashCommand : ITranscribeSlashCommand
{
    public string Name => "help";
    public IReadOnlyList<string> Aliases => new[] { "?" };
    public string Description => "Show available slash commands.";

    public Task<TranscribeSlashResult> ExecuteAsync(
        TranscribeSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var rows = context.SlashCommands.Commands.Select(c => new HelpRow(
            "/" + c.Name + (c.Aliases.Count > 0 ? " (alias /" + string.Join(", /", c.Aliases) + ")" : string.Empty),
            c.Description));

        var columns = new[]
        {
            new TableColumn<HelpRow>("Command", static r => r.CommandLabel),
            new TableColumn<HelpRow>("Description", static r => r.Description),
        };

        context.StatusRenderer.RenderTable(rows, columns);
        return Task.FromResult(TranscribeSlashResult.Continue);
    }

    private sealed record HelpRow(string CommandLabel, string Description);
}
