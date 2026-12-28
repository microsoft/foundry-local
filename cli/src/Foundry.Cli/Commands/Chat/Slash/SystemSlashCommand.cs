// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Chat.Slash;

/// <summary>
/// <c>/system &lt;prompt&gt;</c> — sets or replaces the system prompt for
/// the current chat session. Pass an empty argument to clear it.
/// </summary>
internal sealed class SystemSlashCommand : IChatSlashCommand
{
    public string Name => "system";
    public string Usage => "/system <prompt>";
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "Set system prompt and reset chat; bare /system clears both.";

    public async Task<SlashResult> ExecuteAsync(
        ChatSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        context.Conversation.SetSystemPrompt(argument);
        context.Conversation.Clear();
        context.PendingImages.Clear();
        context.LastResponseId = null;
        context.UseResponsesTransport = false;
        await context.ResetNativeSessionAsync(cancellationToken).ConfigureAwait(false);

        if (context.Conversation.SystemPrompt is null)
        {
            context.Renderer.RenderInfo("System prompt cleared.");
        }
        else
        {
            context.Renderer.RenderSuccess("System prompt updated.");
        }

        return SlashResult.Continue;
    }
}
