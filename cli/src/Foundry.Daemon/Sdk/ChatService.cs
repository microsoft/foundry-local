// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.AI.Foundry.Local;

namespace Foundry.Daemon.Sdk;

internal sealed class ChatService : IChatService
{
    private readonly ICatalogProvider _catalogProvider;

    public ChatService(ICatalogProvider catalogProvider)
    {
        ArgumentNullException.ThrowIfNull(catalogProvider);
        _catalogProvider = catalogProvider;
    }

    internal static string GetVisibleFinalText(IEnumerable<Item> items)
    {
        var assistantText = new System.Text.StringBuilder();
        var directText = new System.Text.StringBuilder();
        foreach (var item in items)
        {
            switch (item)
            {
                case MessageItem { Role: MessageRole.Assistant } message:
                    foreach (var part in message.Parts)
                    {
                        if (part is TextItem { Type: TextItemType.Default } text)
                        {
                            assistantText.Append(text.Text);
                        }
                    }
                    break;
                case TextItem { Type: TextItemType.Default } text:
                    directText.Append(text.Text);
                    break;
            }
        }

        return assistantText.Length > 0
            ? assistantText.ToString()
            : directText.ToString();
    }

    internal static void ThrowIfNoVisibleAssistantText(string finalText, FinishReason finishReason)
    {
        if (!string.IsNullOrWhiteSpace(finalText) ||
            finishReason == FinishReason.Length)
        {
            return;
        }

        throw new Foundry.Core.Errors.ServerException(
            "The model completed without producing visible assistant text.");
    }

    public async Task<IChatSession> CreateSessionAsync(
        string aliasOrId, CancellationToken cancellationToken = default)
    {
        var model = await ResolveModelAsync(aliasOrId, cancellationToken).ConfigureAwait(false);
        return await CreateSessionAsync(model, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<IModel> ResolveModelAsync(
        string aliasOrId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        var resolution = await ModelCatalogService
            .ResolveModelAsync(_catalogProvider, aliasOrId, cancellationToken)
            .ConfigureAwait(false);
        return resolution.Model ?? throw new Foundry.Core.Errors.ModelNotFoundException(aliasOrId);
    }

    internal static async Task<IChatSession> CreateSessionAsync(
        IModel model, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(model);
        await model.LoadAsync(cancellationToken).ConfigureAwait(false);
        return new Session(new ChatSession(model));
    }

    private sealed class Session : IChatSession
    {
        private readonly ChatSession _session;
        public Session(ChatSession session) => _session = session;
        public async IAsyncEnumerable<ChatResponse> StreamCompletionAsync(
            IReadOnlyList<Foundry.Core.Sdk.Dtos.ChatMessage> messages,
            ChatCompletionOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(messages);
            using var request = new Request();
            foreach (var message in messages)
            {
                request.AddItem(MapMessage(message));
            }
            if (options is not null)
            {
                request.SetOptions(new RequestOptions
                {
                    Search = new SearchOptions
                    {
                        MaxOutputTokens = options.MaxTokens,
                        Temperature = options.Temperature is double value ? (float)value : null
                    },
                });
            }

            _session.SetStreaming(true);
            await using var stream = _session.ProcessStreamingRequestAsync(request, cancellationToken);
            var emittedVisibleText = false;
            await foreach (var item in stream.ConfigureAwait(false))
            {
                using (item)
                {
                    if (item is TextItem { Type: TextItemType.Default } text &&
                        !string.IsNullOrEmpty(text.Text))
                    {
                        emittedVisibleText |= !string.IsNullOrWhiteSpace(text.Text);
                        yield return new ChatResponse { ContentDelta = text.Text };
                    }
                }
            }
            using var final = await stream.FinalResponse.ConfigureAwait(false);
            if (final.FinishReason == FinishReason.Error)
            {
                throw new Foundry.Core.Errors.ServerException("The model failed to complete the chat response.");
            }
            var finalText = string.Empty;
            if (!emittedVisibleText)
            {
                finalText = GetVisibleFinalText(final);
                ThrowIfNoVisibleAssistantText(finalText, final.FinishReason);
            }
            var usage = final.GetUsage();
            yield return new ChatResponse
            {
                IsTerminal = true,
                ContentDelta = emittedVisibleText ? string.Empty : finalText,
                FinishReason = MapFinishReason(final.FinishReason),
                PromptTokens = usage.PromptTokens,
                CompletionTokens = usage.CompletionTokens,
            };
        }

        public ValueTask DisposeAsync()
        {
            _session.Dispose();
            return ValueTask.CompletedTask;
        }

        private static MessageItem MapMessage(Foundry.Core.Sdk.Dtos.ChatMessage message) => message.Role switch
        {
            ChatRole.System => MessageItem.System(message.Content),
            ChatRole.User => MessageItem.User(message.Content),
            ChatRole.Assistant => MessageItem.Assistant(message.Content),
            ChatRole.Tool => new MessageItem(MessageRole.Tool, message.Content),
            _ => throw new ArgumentOutOfRangeException(nameof(message), message.Role, "Unknown chat role."),
        };

        private static string? MapFinishReason(FinishReason reason) => reason switch
        {
            FinishReason.None => null,
            FinishReason.Stop => "stop",
            FinishReason.Length => "length",
            FinishReason.ToolCalls => "tool_calls",
            _ => null,
        };
    }
}
