// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat.Images;
using Foundry.Cli.Commands.Chat.Markdown;
using Foundry.Cli.Commands.Chat.Slash;
using Foundry.Core.Output;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Chat;

/// <summary>
/// Mutable per-session state and shared services made available to every
/// slash command. Created once per <c>foundry chat</c> invocation, never
/// shared across sessions.
/// </summary>
public sealed class ChatSessionContext
{
    private Func<CancellationToken, Task> _resetNativeSession =
        static cancellationToken =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

    public ChatSessionContext(
        ChatConversation conversation,
        IOutputRenderer renderer,
        IChatMarkdownRenderer markdownRenderer,
        SlashCommandRouter slashCommands,
        ModelDetail model,
        ChatCompletionOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(conversation);
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(markdownRenderer);
        ArgumentNullException.ThrowIfNull(slashCommands);
        ArgumentNullException.ThrowIfNull(model);

        Conversation = conversation;
        Renderer = renderer;
        MarkdownRenderer = markdownRenderer;
        SlashCommands = slashCommands;
        Model = model;
        Options = options ?? new ChatCompletionOptions();
    }

    /// <summary>The in-memory message history for this session.</summary>
    public ChatConversation Conversation { get; }

    /// <summary>Status / informational sink. Same renderer used by the rest of the CLI.</summary>
    public IOutputRenderer Renderer { get; }

    /// <summary>Markdown renderer used by the chat loop's two-phase rendering.</summary>
    public IChatMarkdownRenderer MarkdownRenderer { get; }

    /// <summary>Slash-command registry; exposed so <c>/help</c> can enumerate it.</summary>
    public SlashCommandRouter SlashCommands { get; }

    /// <summary>Resolved model the chat session is bound to.</summary>
    public ModelDetail Model { get; }

    /// <summary>
    /// Sampling knobs applied to every completion in this session. Mutable
    /// so <c>/temperature</c> and <c>/max-tokens</c> can update them
    /// mid-session without rebuilding the context.
    /// </summary>
    public ChatCompletionOptions Options { get; set; }

    /// <summary>
    /// Images queued by <c>/image</c> or <c>--image</c> to attach to the next
    /// user turn. Drained on successful submission; preserved on per-turn
    /// cancellation or daemon error so retry doesn't require re-attaching.
    /// Reset by <c>/clear</c> or <c>/system</c>.
    /// </summary>
    public IList<ImageAttachment> PendingImages { get; } = new List<ImageAttachment>();

    /// <summary>
    /// The Responses-API <c>response.id</c> returned by the most recent
    /// successful turn. Threaded back as <c>previous_response_id</c> on the
    /// next call to keep image context. Reset by <c>/clear</c> or
    /// <c>/system</c>.
    /// </summary>
    public string? LastResponseId { get; set; }

    /// <summary>
    /// <c>true</c> once the session has switched to the Responses transport
    /// (the first turn that attached an image to a multimodal model). Sticky
    /// for the rest of the session — every subsequent turn, including pure
    /// text ones, stays on Responses so server-side image context isn't lost.
    /// Reset by <c>/clear</c> or <c>/system</c>.
    /// </summary>
    public bool UseResponsesTransport { get; set; }

    internal GenerationUsage? LastUsage { get; private set; }

    internal string? LastFinishReason { get; private set; }

    internal GenerationTiming? LastTiming { get; private set; }

    internal GenerationUsage CumulativeUsage { get; private set; } = GenerationUsage.Zero;

    internal bool HasCumulativeUsage { get; private set; }

    internal void SetNativeSessionReset(Func<CancellationToken, Task> resetNativeSession)
    {
        ArgumentNullException.ThrowIfNull(resetNativeSession);
        _resetNativeSession = resetNativeSession;
    }

    internal void RecordSuccessfulResult(GenerationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        LastUsage = result.Usage;
        LastFinishReason = result.FinishReason;
        LastTiming = result.Timing;
        if (result.Usage is not null)
        {
            CumulativeUsage += result.Usage;
            HasCumulativeUsage = true;
        }
    }

    internal async Task ResetNativeSessionAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _resetNativeSession(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            PendingImages.Clear();
            LastResponseId = null;
            UseResponsesTransport = false;
            LastUsage = null;
            LastFinishReason = null;
            LastTiming = null;
            CumulativeUsage = GenerationUsage.Zero;
            HasCumulativeUsage = false;
        }
    }
}
