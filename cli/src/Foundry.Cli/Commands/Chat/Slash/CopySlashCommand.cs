// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Platform;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Chat.Slash;

/// <summary>
/// <c>/copy</c> copies the previous assistant response to the clipboard.
/// </summary>
internal sealed class CopySlashCommand : IChatSlashCommand
{
    private readonly Action<string>? _copyToClipboard;

    public CopySlashCommand(Action<string>? copyToClipboard)
    {
        _copyToClipboard = copyToClipboard;
    }

    public string Name => "copy";

    public IReadOnlyList<string> Aliases => Array.Empty<string>();

    public string Description => "Copy the previous assistant response to the clipboard.";

    public Task<SlashResult> ExecuteAsync(
        ChatSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var response = context.Conversation.Turns
            .LastOrDefault(static t => t.Role == ChatRole.Assistant);
        if (response is null)
        {
            context.Renderer.RenderError(new FoundryException(
                ErrorCode.InvalidArgument,
                "No assistant response to copy.",
                hint: "Ask a question first, then type /copy."));
            return Task.FromResult(SlashResult.Continue);
        }

        if (_copyToClipboard is null)
        {
            context.Renderer.RenderError(ClipboardErrors.Unavailable());
            return Task.FromResult(SlashResult.Continue);
        }

        try
        {
            _copyToClipboard(response.Content);
            context.Renderer.RenderSuccess("Copied previous assistant response to clipboard.");
        }
        catch (PlatformNotSupportedException ex)
        {
            context.Renderer.RenderError(ClipboardErrors.Unavailable(ex));
        }
        catch (InvalidOperationException ex)
        {
            context.Renderer.RenderError(new FoundryException(
                ErrorCode.InvalidArgument,
                ClipboardErrors.UnavailableMessage,
                ClipboardErrors.BuildHint(),
                ex));
        }

        return Task.FromResult(SlashResult.Continue);
    }
}
