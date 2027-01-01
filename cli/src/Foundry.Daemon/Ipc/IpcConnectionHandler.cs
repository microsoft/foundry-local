// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Text.Json;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Errors;
using Microsoft.Extensions.Logging;

namespace Foundry.Daemon.Ipc;

/// <summary>
/// Per-connection accept-loop body. Owns one duplex <see cref="Stream"/>
/// for the lifetime of the client connection: performs handshake → reads
/// requests → dispatches them → writes responses, until EOF / cancellation
/// / fatal write failure.
/// </summary>
/// <remarks>
/// <para>
/// The handshake has a deadline covering the first frame and reply.
/// Established connections run until disconnect or daemon shutdown.
/// </para>
/// <para>
/// Concurrency: at most one in-flight request per connection. The reader
/// looks ahead during dispatch to detect client disconnects. Pipelining
/// before a terminal response begins closes the connection;
/// if a client wants concurrency it opens multiple connections (matches the
/// per-command CLI usage pattern and lets <see cref="IpcServer"/>'s
/// concurrency cap stay simple).
/// </para>
/// </remarks>
public sealed class IpcConnectionHandler
{
    internal static readonly TimeSpan DefaultHandshakeTimeout = TimeSpan.FromSeconds(5);

    private readonly Stream _stream;
    private readonly bool _ownsStream;
    private readonly IpcDispatcher _dispatcher;
    private readonly string _serverAppVersion;
    private readonly ILogger<IpcConnectionHandler>? _logger;
    private readonly Func<bool>? _authenticatePeer;

    internal TimeSpan HandshakeTimeout { get; init; } = DefaultHandshakeTimeout;
    internal TimeProvider HandshakeTimeProvider { get; init; } = TimeProvider.System;
    internal IpcResponsesOwnerBudget? ResponsesOwnerBudget { get; init; }

    public IpcConnectionHandler(
        Stream stream,
        bool ownsStream,
        IpcDispatcher dispatcher,
        string serverAppVersion,
        ILogger<IpcConnectionHandler>? logger = null,
        Func<bool>? authenticatePeer = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentException.ThrowIfNullOrEmpty(serverAppVersion);

        _stream = stream;
        _ownsStream = ownsStream;
        _dispatcher = dispatcher;
        _serverAppVersion = serverAppVersion;
        _logger = logger;
        _authenticatePeer = authenticatePeer;
    }

    /// <summary>
    /// Runs the per-connection request loop until EOF or cancellation.
    /// Always disposes the underlying stream on exit (when owned).
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        using var connectionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var connectionToken = connectionCts.Token;
        using var channel = new IpcResponseChannel(_stream, ResponsesOwnerBudget);
        // Single shared frame enumerator — the framer's internal buffer must
        // not be discarded mid-connection, otherwise over-read bytes
        // following the handshake frame would be lost.
        await using var frames = NdjsonFramer.ReadFramesAsync(_stream, connectionToken)
            .GetAsyncEnumerator(connectionToken);
        Task<bool>? nextFrame = null;

        try
        {
            await using (var deadline = new HandshakeDeadline(connectionCts, HandshakeTimeProvider, HandshakeTimeout))
            {
                try
                {
                    if (!await PerformHandshakeAsync(frames, deadline, connectionToken).ConfigureAwait(false))
                    {
                        return;
                    }
                }
                catch (OperationCanceledException) when (deadline.TimedOut && !cancellationToken.IsCancellationRequested)
                {
                    _logger?.LogDebug("IPC handshake timed out.");
                    return;
                }
            }

            connectionToken.ThrowIfCancellationRequested();
            nextFrame = ReadNextFrameAsync(frames, channel, connectionCts);
            while (await nextFrame.ConfigureAwait(false))
            {
                IpcMessage? message;
                try
                {
                    message = JsonSerializer.Deserialize(frames.Current.Span, IpcJsonContext.Default.IpcMessage);
                }
                catch (JsonException ex)
                {
                    _logger?.LogWarning(ex, "Discarding malformed IPC frame.");
                    nextFrame = ReadNextFrameAsync(frames, channel, connectionCts);
                    continue;
                }

                if (message is not IpcRequest request)
                {
                    _logger?.LogWarning("Ignoring unexpected message kind '{Kind}' on server connection.", message?.GetType().Name);
                    nextFrame = ReadNextFrameAsync(frames, channel, connectionCts);
                    continue;
                }

                channel.BeginRequest();
                // Deserialize before advancing: the framer reuses its buffer.
                nextFrame = ReadNextFrameAsync(frames, channel, connectionCts);
                connectionToken.ThrowIfCancellationRequested();
                await _dispatcher.DispatchAsync(request, channel, connectionToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Graceful drain on Stop. Don't propagate.
        }
        catch (IOException ex)
        {
            // Client disconnected mid-stream — normal. Logged at debug level.
            _logger?.LogDebug(ex, "IPC connection terminated by transport.");
        }
        finally
        {
            try
            {
                connectionCts.Cancel();
                if (nextFrame is not null)
                {
                    try
                    {
                        await nextFrame.ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (connectionToken.IsCancellationRequested)
                    {
                        // Finish the pending read before disposing its enumerator.
                    }
                }
            }
            finally
            {
                try
                {
                    if (_ownsStream)
                    {
                        await _stream.DisposeAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    await channel.CleanupAsync(_logger).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task<bool> ReadNextFrameAsync(
        IAsyncEnumerator<ReadOnlyMemory<byte>> frames,
        IpcResponseChannel channel,
        CancellationTokenSource connectionCts)
    {
        var hasFrame = false;
        try
        {
            hasFrame = await frames.MoveNextAsync().ConfigureAwait(false);
            if (hasFrame && channel.IsRequestInProgress)
            {
                _logger?.LogWarning("IPC request pipelining is not supported; closing connection.");
                hasFrame = false;
            }
            return hasFrame;
        }
        catch (IOException ex)
        {
            _logger?.LogDebug(ex, "IPC connection terminated by transport.");
            return false;
        }
        finally
        {
            if (!hasFrame)
            {
                connectionCts.Cancel();
            }
        }
    }

    private async Task<bool> PerformHandshakeAsync(
        IAsyncEnumerator<ReadOnlyMemory<byte>> frames,
        HandshakeDeadline deadline,
        CancellationToken cancellationToken)
    {
        // Server protocol: read the client's handshake first, then send our
        // own. This lets us reject mismatched-version clients with a
        // dedicated error response BEFORE doing any work.
        if (!await frames.MoveNextAsync().ConfigureAwait(false))
        {
            return false; // client disconnected before sending handshake.
        }

        // Windows identifies the sender of the last pipe read. Verify before processing the frame.
        if (_authenticatePeer is not null && !_authenticatePeer())
        {
            _logger?.LogWarning("Could not verify the IPC client's user; closing connection.");
            return false;
        }

        IpcMessage? clientMessage;
        try
        {
            clientMessage = JsonSerializer.Deserialize(frames.Current.Span, IpcJsonContext.Default.IpcMessage);
        }
        catch (JsonException ex)
        {
            _logger?.LogWarning(ex, "Client sent malformed handshake; closing connection.");
            return false;
        }

        if (clientMessage is not DaemonHandshakeMessage clientHandshake)
        {
            _logger?.LogWarning("Client first message was not a handshake; closing connection.");
            return false;
        }

        // Always send our handshake reply so the client can see our protocol
        // version even when it's a mismatch (helps diagnose).
        var serverHandshake = new DaemonHandshakeMessage(
            HandshakeRoles.Server,
            ProtocolVersion.Current,
            _serverAppVersion)
        {
            SupportsResponsesOwnership = ResponsesOwnerBudget?.Enabled != false && _dispatcher.HasHandler(IpcOps.ResponsesOpen),
        };

        var bytes = JsonSerializer.SerializeToUtf8Bytes<IpcMessage>(serverHandshake, IpcJsonContext.Default.IpcMessage);
        await NdjsonFramer.WriteFrameAsync(_stream, bytes, cancellationToken).ConfigureAwait(false);
        await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);

        if (clientHandshake.ProtocolVersion != ProtocolVersion.Current)
        {
            _logger?.LogWarning(
                "Client protocol version {Client} != server {Server}; closing.",
                clientHandshake.ProtocolVersion, ProtocolVersion.Current);
            return false;
        }

        // Commit inside the handshake, before returning to the request loop.
        return deadline.TryComplete();
    }

    private sealed class HandshakeDeadline : IAsyncDisposable
    {
        private const int Pending = 0;
        private const int Complete = 1;
        private const int Expired = 2;

        private readonly CancellationTokenSource _connectionCts;
        private readonly ITimer _timer;
        private int _state;

        public HandshakeDeadline(CancellationTokenSource connectionCts, TimeProvider timeProvider, TimeSpan timeout)
        {
            _connectionCts = connectionCts;
            _timer = timeProvider.CreateTimer(static state => ((HandshakeDeadline)state!).Expire(),
                this, timeout, Timeout.InfiniteTimeSpan);
        }

        public bool TimedOut => Volatile.Read(ref _state) == Expired;

        public bool TryComplete() => Interlocked.CompareExchange(ref _state, Complete, Pending) == Pending;

        private void Expire()
        {
            if (Interlocked.CompareExchange(ref _state, Expired, Pending) == Pending)
            {
                _connectionCts.Cancel();
            }
        }

        // Drain any queued callback before the connection cancellation source can be disposed.
        public ValueTask DisposeAsync() => _timer.DisposeAsync();
    }
}

internal sealed class IpcResponsesOwnerBudget(int capacity)
{
    private readonly Lock _sync = new();
    private int _available = capacity;

    public bool Enabled { get; } = capacity > 0;

    public bool TryAcquire()
    {
        lock (_sync)
        {
            if (_available == 0)
            {
                return false;
            }
            _available--;
            return true;
        }
    }

    public void Release()
    {
        lock (_sync)
        {
            _available++;
        }
    }
}

/// <summary>
/// Default <see cref="IIpcResponseChannel"/> implementation: serializes
/// messages with the source-gen <see cref="IpcJsonContext"/> and writes
/// them as NDJSON frames over the per-connection stream. Serializes writes
/// with a mutex so progress / response interleaving is deterministic.
/// </summary>
internal sealed class IpcResponseChannel : IIpcResponseChannel, IDisposable
{
    private readonly Stream _stream;
    private readonly IpcResponsesOwnerBudget? _responsesOwnerBudget;
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private int _requestInProgress;
    private readonly ConcurrentDictionary<object, Func<ValueTask>> _disconnectCleanup = new();

    internal bool IsRequestInProgress => Volatile.Read(ref _requestInProgress) != 0;

    internal void BeginRequest() => Volatile.Write(ref _requestInProgress, 1);

    public IpcResponseChannel(Stream stream, IpcResponsesOwnerBudget? responsesOwnerBudget = null)
    {
        _stream = stream;
        _responsesOwnerBudget = responsesOwnerBudget;
    }

    internal bool IsResponsesOwner { get; private set; }

    internal bool TryReserveResponsesOwnerSlot()
    {
        if (IsResponsesOwner || _responsesOwnerBudget?.TryAcquire() == false)
        {
            return false;
        }
        IsResponsesOwner = true;
        return true;
    }

    internal void ReleaseResponsesOwnerSlot()
    {
        if (!IsResponsesOwner)
        {
            return;
        }
        IsResponsesOwner = false;
        _responsesOwnerBudget?.Release();
    }

    internal Action RegisterDisconnectCleanup(Func<ValueTask> cleanup)
    {
        var key = new object();
        _disconnectCleanup[key] = cleanup;
        return () => _disconnectCleanup.TryRemove(key, out _);
    }

    internal async Task CleanupAsync(ILogger? logger)
    {
        foreach (var key in _disconnectCleanup.Keys)
        {
            if (!_disconnectCleanup.TryRemove(key, out var cleanup))
            {
                continue;
            }

            try
            {
                await cleanup().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                try { logger?.LogWarning(ex, "IPC disconnect cleanup failed."); }
                catch (Exception) { /* Continue cleaning up the remaining resources. */ }
            }
        }
    }

    public Task SendProgressAsync(string correlationId, string opId, string stage, double? percent, string? message, JsonElement payload, CancellationToken cancellationToken)
        => SendAsync(new IpcProgress(opId, stage, percent, message, payload) { CorrelationId = correlationId }, cancellationToken);

    public Task SendStreamEventAsync(string correlationId, string opId, string eventType, JsonElement payload, CancellationToken cancellationToken)
        => SendAsync(new IpcStreamEvent(opId, eventType, payload) { CorrelationId = correlationId }, cancellationToken);

    public Task SendResponseAsync(string correlationId, string opId, JsonElement result, CancellationToken cancellationToken)
        => SendAsync(new IpcResponse(opId, result) { CorrelationId = correlationId }, cancellationToken);

    public Task SendErrorAsync(string correlationId, string opId, string errorKind, string message, JsonElement payload, CancellationToken cancellationToken)
        => SendAsync(new IpcError(opId, errorKind, message, payload) { CorrelationId = correlationId }, cancellationToken);

    private async Task SendAsync(IpcMessage msg, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(msg, IpcJsonContext.Default.IpcMessage);

        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (msg is IpcResponse or IpcError)
            {
                // Arm the next read before publishing the response: a fast client
                // may send its next request before this write's continuation runs.
                Volatile.Write(ref _requestInProgress, 0);
            }
            await NdjsonFramer.WriteFrameAsync(_stream, bytes, cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _mutex.Release();
        }
    }

    public void Dispose()
    {
        ReleaseResponsesOwnerSlot();
        _mutex.Dispose();
    }
}
