// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using Foundry.Core.Output;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Chat.Slash;

/// <summary>
/// <c>/history</c> — shows every recorded turn truncated to 100 characters
/// with a UTC timestamp.
/// </summary>
internal sealed class HistorySlashCommand : IChatSlashCommand
{
    private const int MaxContentChars = 100;

    public string Name => "history";
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "Show the conversation history.";

    public Task<SlashResult> ExecuteAsync(
        ChatSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (context.Conversation.Turns.Count == 0)
        {
            context.Renderer.RenderInfo("No messages yet.");
            return Task.FromResult(SlashResult.Continue);
        }

        var rows = context.Conversation.Turns.Select(t => new HistoryRow(
            t.Timestamp.ToString("HH:mm:ss", CultureInfo.InvariantCulture),
            RoleLabel(t.Role),
            FormatMessage(t)));

        var columns = new[]
        {
            new TableColumn<HistoryRow>("Time", static r => r.Time),
            new TableColumn<HistoryRow>("Role", static r => r.Role),
            new TableColumn<HistoryRow>("Message", static r => r.Message),
        };

        context.Renderer.RenderTable(rows, columns);
        return Task.FromResult(SlashResult.Continue);
    }

    private static string FormatMessage(ChatTurn turn)
    {
        var truncated = Truncate(turn.Content);
        if (turn.Attachments.Count == 0)
        {
            return truncated;
        }

        var markers = string.Join(' ', turn.Attachments.Select(a => $"[image: {a.FileName}]"));
        return truncated.Length == 0 ? markers : $"{truncated} {markers}";
    }

    private static string Truncate(string content)
    {
        // Replace newlines with a visible glyph so the row stays one line.
        var oneLine = content.ReplaceLineEndings(" ⏎ ");
        return oneLine.Length <= MaxContentChars
            ? oneLine
            : oneLine[..MaxContentChars] + "…";
    }

    private static string RoleLabel(ChatRole role) => role switch
    {
        ChatRole.System => "system",
        ChatRole.User => "user",
        ChatRole.Assistant => "assistant",
        ChatRole.Tool => "tool",
        _ => role.ToString().ToLowerInvariant(),
    };

    private sealed record HistoryRow(string Time, string Role, string Message);
}
