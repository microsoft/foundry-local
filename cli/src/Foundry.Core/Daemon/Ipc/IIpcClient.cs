// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Daemon.Ipc;

/// <summary>
/// CLI-side IPC client. Wraps a single connected transport
/// and exchanges <see cref="IpcMessage"/>s with the daemon.
/// </summary>
/// <remarks>
/// <para>
/// Lifetime contract: a single instance owns one CLI ↔ daemon connection.
/// Implementations are NOT required to be thread-safe across concurrent
/// <c>RequestAsync</c> calls (callers serialize, or open one client per
/// concurrent request); this matches the typical CLI usage pattern of one
/// command = one client = one in-flight op.
/// </para>
/// <para>
/// On any transport failure the implementation throws
/// <see cref="Errors.DaemonUnreachableException"/> — fail-fast per the
/// scope-doc, letting the caller decide whether to
/// respawn the daemon and retry.
/// </para>
/// </remarks>
public interface IIpcClient : IAsyncDisposable
{
    bool SupportsResponsesOwnership => false;

    /// <summary>
    /// Performs a unary request/response op. Sends an <see cref="IpcRequest"/>,
    /// awaits the matching <see cref="IpcResponse"/>. Streaming progress
    /// messages received in the meantime are silently dropped — use
    /// <see cref="RequestStreamAsync"/> if you need them.
    /// </summary>
    /// <typeparam name="TArgs">Op-specific args type.</typeparam>
    /// <typeparam name="TResponse">Op-specific result type.</typeparam>
    /// <param name="opId">Op identifier (e.g. <c>"daemon.status"</c>).</param>
    /// <param name="args">Op-specific args.</param>
    /// <param name="argsTypeInfo">Source-gen JSON type info for <typeparamref name="TArgs"/>.</param>
    /// <param name="responseTypeInfo">Source-gen JSON type info for <typeparamref name="TResponse"/>.</param>
    /// <param name="cancellationToken">Honored — closes the transport, daemon-side handler observes its own token.</param>
    Task<TResponse> RequestAsync<TArgs, TResponse>(
        string opId,
        TArgs args,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> argsTypeInfo,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Performs a streaming op. Yields every <see cref="IpcMessage"/> the
    /// daemon emits for this correlation id — <see cref="IpcProgress"/>,
    /// <see cref="IpcStreamEvent"/>, terminating <see cref="IpcResponse"/> /
    /// <see cref="IpcError"/>. Caller decides which kinds matter.
    /// </summary>
    IAsyncEnumerable<IpcMessage> RequestStreamAsync<TArgs>(
        string opId,
        TArgs args,
        System.Text.Json.Serialization.Metadata.JsonTypeInfo<TArgs> argsTypeInfo,
        CancellationToken cancellationToken = default);
}
