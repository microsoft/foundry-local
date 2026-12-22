// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Chat.Slash;

/// <summary>
/// <c>/clear</c> — drops every recorded turn. The system prompt (if any) is
/// preserved so the user doesn't have to re-paste it after a reset.
/// </summary>
internal sealed class ClearSlashCommand : IChatSlashCommand
{
    public string Name => "clear";
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "Clear the conversation history (keeps the system prompt).";

    public async Task<SlashResult> ExecuteAsync(
        ChatSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Conversation.Clear();
        context.PendingImages.Clear();
        context.LastResponseId = null;
        context.UseResponsesTransport = false;
        await context.ResetNativeSessionAsync(cancellationToken).ConfigureAwait(false);
        context.Renderer.RenderInfo("Conversation cleared.");
        return SlashResult.Continue;
    }
}
