// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Sdk;

/// <summary>
/// Streaming chat completion service. Wraps the SDK's <c>ChatSession</c>
/// behind our DTO surface; per-conversation sessions are released when the
/// returned <see cref="IChatSession"/> is disposed.
/// </summary>
public interface IChatService
{
    /// <summary>
    /// Opens a chat session against <paramref name="aliasOrId"/>. The model is
    /// loaded if necessary. Dispose the session to release the underlying
    /// SDK session.
    /// </summary>
    Task<IChatSession> CreateSessionAsync(string aliasOrId, CancellationToken cancellationToken = default);
}

/// <summary>
/// One chat conversation. Owns the SDK chat session; dispose to release it.
/// </summary>
public interface IChatSession : IAsyncDisposable
{
    /// <summary>
    /// Streams an assistant response to <paramref name="messages"/>. The first
    /// message in the sequence is typically a <see cref="ChatRole.System"/>
    /// prompt; the last is the new user turn.
    /// </summary>
    IAsyncEnumerable<ChatResponse> StreamCompletionAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatCompletionOptions? options = null,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Discards the native conversation state while keeping this logical
    /// session usable for a new context.
    /// </summary>
    Task ResetAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
