// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Sdk;

/// <summary>
/// Streaming completion service backed by the local Responses API
/// (<c>POST /v1/responses</c>). Carries image inputs that the FFI chat
/// client (<see cref="IChatService"/>) cannot. Per-session HTTP wiring
/// is released when the returned <see cref="IResponsesSession"/> is
/// disposed.
/// </summary>
public interface IResponsesService
{
    /// <summary>
    /// Opens a Responses session against <paramref name="aliasOrId"/>.
    /// The model is loaded if necessary.
    /// </summary>
    Task<IResponsesSession> CreateSessionAsync(string aliasOrId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a stored response and the server-side conversation state that
    /// depends on it. Deleting an already-absent response is treated as
    /// successful cleanup.
    /// </summary>
    Task DeleteResponseAsync(string responseId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    /// <summary>Deletes a stored response from the catalog that produced it.</summary>
    Task DeleteResponseAsync(
        string responseId,
        string? catalogName,
        CancellationToken cancellationToken = default) =>
        DeleteResponseAsync(responseId, cancellationToken);
}

/// <summary>
/// One Responses conversation. Multi-turn continuation is achieved by
/// passing the previous call's <see cref="ResponseChunk.ResponseId"/>
/// as <c>previousResponseId</c> on the next call (the server keeps the
/// prior input + output associated with that id while
/// <c>store=true</c>). Caller-facing implementations delete stored roots
/// created by the session when it is disposed.
/// </summary>
public interface IResponsesSession : IAsyncDisposable
{
    /// <summary>
    /// Streams an assistant response for <paramref name="input"/>. The
    /// terminal chunk carries the new <see cref="ResponseChunk.ResponseId"/>
    /// the caller must thread back as
    /// <paramref name="previousResponseId"/> on the next call to
    /// preserve server-side state (image context, prior assistant text).
    /// </summary>
    IAsyncEnumerable<ResponseChunk> StreamResponseAsync(
        IReadOnlyList<ResponseInputTurn> input,
        string? previousResponseId,
        ChatCompletionOptions? options = null,
        CancellationToken cancellationToken = default);
}
