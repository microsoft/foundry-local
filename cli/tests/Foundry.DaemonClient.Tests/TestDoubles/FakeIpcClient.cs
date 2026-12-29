// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Foundry.Core.Daemon.Ipc;

namespace Foundry.DaemonClient.Tests.TestDoubles;

/// <summary>
/// Scriptable in-memory <see cref="IIpcClient"/> for unit tests. Lets a test
/// queue up canned responses or streams keyed by op id; the client records
/// every call so assertions can verify the request payloads it received.
/// </summary>
/// <remarks>
/// We deliberately do not exercise real pipes / sockets here — that's the
/// transport's job. Gateway logic and service mappings are fully testable
/// against a request/response recorder.
/// </remarks>
public sealed class FakeIpcClient : IIpcClient
{
    private readonly ConcurrentQueue<Func<string, object?, CancellationToken, Task<object?>>> _responders = new();
    private readonly ConcurrentQueue<Func<string, object?, CancellationToken, IAsyncEnumerable<IpcMessage>>> _streamResponders = new();
    private readonly ConcurrentQueue<RecordedCall> _calls = new();

    public bool Disposed { get; private set; }
    public bool SupportsResponsesOwnership { get; init; }

    public IReadOnlyList<RecordedCall> Calls => _calls.ToArray();

    /// <summary>Enqueue a single-request handler. Supplying a typed handler
    /// avoids ambiguous boxing at the call site.</summary>
    public void EnqueueResponse<TArgs, TResponse>(Func<string, TArgs, TResponse> handler)
    {
        _responders.Enqueue((opId, args, _) =>
        {
            var typed = (TArgs)args!;
            object? result = handler(opId, typed);
            return Task.FromResult(result);
        });
    }

    public void EnqueueResponse<TArgs, TResponse>(
        Func<string, TArgs, CancellationToken, Task<TResponse>> handler)
    {
        _responders.Enqueue(async (opId, args, cancellationToken) =>
        {
            var typed = (TArgs)args!;
            return await handler(opId, typed, cancellationToken).ConfigureAwait(false);
        });
    }

    /// <summary>Enqueue a single-request handler that throws. Used to script
    /// handshake / transport failure scenarios.</summary>
    public void EnqueueException(Exception exception)
    {
        _responders.Enqueue((_, _, _) => throw exception);
    }

    /// <summary>Enqueue a streaming handler. The async enumerable yields the
    /// envelope frames (progress / stream-event / response / error) in order.</summary>
    public void EnqueueStream<TArgs>(Func<string, TArgs, CancellationToken, IAsyncEnumerable<IpcMessage>> handler)
    {
        _streamResponders.Enqueue((opId, args, ct) =>
        {
            var typed = (TArgs)args!;
            return handler(opId, typed, ct);
        });
    }

    public async Task<TResponse> RequestAsync<TArgs, TResponse>(
        string opId,
        TArgs args,
        JsonTypeInfo<TArgs> argsTypeInfo,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken = default)
    {
        _calls.Enqueue(new RecordedCall(opId, args, IsStreaming: false));

        if (!_responders.TryDequeue(out var responder))
        {
            throw new InvalidOperationException(
                $"FakeIpcClient: no response queued for op '{opId}'. Call EnqueueResponse first.");
        }

        var raw = await responder(opId, args, cancellationToken).ConfigureAwait(false);
        if (raw is null && default(TResponse) is null)
        {
            return default!;
        }
        return (TResponse)raw!;
    }

    public IAsyncEnumerable<IpcMessage> RequestStreamAsync<TArgs>(
        string opId,
        TArgs args,
        JsonTypeInfo<TArgs> argsTypeInfo,
        CancellationToken cancellationToken = default)
    {
        _calls.Enqueue(new RecordedCall(opId, args, IsStreaming: true));

        if (!_streamResponders.TryDequeue(out var responder))
        {
            throw new InvalidOperationException(
                $"FakeIpcClient: no stream queued for op '{opId}'. Call EnqueueStream first.");
        }

        return responder(opId, args, cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }

    /// <summary>Helper for tests: yields the supplied frames as an async sequence.</summary>
    public static async IAsyncEnumerable<IpcMessage> AsStream(
        IEnumerable<IpcMessage> frames,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        foreach (var frame in frames)
        {
            ct.ThrowIfCancellationRequested();
            yield return frame;
            await Task.Yield();
        }
    }

    /// <summary>
    /// Builds an <see cref="IpcStreamEvent"/> by serializing <paramref name="payload"/>
    /// to a <see cref="JsonElement"/> via <paramref name="typeInfo"/>. Mirrors how
    /// the daemon would frame typed payloads on the wire so service tests
    /// exercise the same deserialization path the production code uses.
    /// </summary>
    public static IpcStreamEvent StreamEvent<T>(string opId, T payload, JsonTypeInfo<T> typeInfo, string eventType = "event")
        => new(opId, eventType, JsonSerializer.SerializeToElement(payload, typeInfo));

    /// <summary>Builds an <see cref="IpcResponse"/> with a serialized typed payload.</summary>
    public static IpcResponse Response<T>(string opId, T result, JsonTypeInfo<T> typeInfo)
        => new(opId, JsonSerializer.SerializeToElement(result, typeInfo));

    /// <summary>Builds an empty (no-payload) <see cref="IpcResponse"/> — used as
    /// the terminal frame of streaming ops whose only signal is "done".</summary>
    public static IpcResponse EmptyResponse(string opId)
        => new(opId, default);

    /// <summary>Builds an <see cref="IpcProgress"/> frame for streaming-progress tests.</summary>
    public static IpcProgress Progress(string opId, double percent, string? message = null, string stage = "running")
        => new(opId, stage, percent, message, default);

    /// <summary>Builds an <see cref="IpcError"/> frame for failure-path tests.</summary>
    public static IpcError Error(string opId, string errorKind, string message)
        => new(opId, errorKind, message, default);

    /// <summary>Builds an <see cref="IpcError"/> frame with a typed payload (e.g. <c>{"state":"initializing"}</c>).</summary>
    public static IpcError Error(string opId, string errorKind, string message, System.Text.Json.JsonElement payload)
        => new(opId, errorKind, message, payload);

    public sealed record RecordedCall(string OpId, object? Args, bool IsStreaming);
}
