// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Errors;

namespace Foundry.DaemonClient.Ipc;

/// <summary>
/// CLI-side <see cref="IIpcClient"/> implementation.
/// </summary>
/// <remarks>
/// <para>
/// Connection is supplied as a duplex <see cref="Stream"/> by the factory
/// methods (<see cref="ConnectAsync"/> for production, or the
/// <see cref="WrapStream"/> seam for in-memory test pairs). Concrete
/// transport selection (<c>NamedPipeClientStream</c> vs Unix
/// <c>Socket</c>) lives in <see cref="DaemonProcessLauncher"/>'s territory
/// this class is transport-agnostic so its tests can use any
/// duplex stream.
/// </para>
/// <para>
/// Concurrency: a single <see cref="IpcClient"/> serializes
/// requests on its underlying stream. Multiple in-flight ops on the same
/// connection are NOT supported in v1 — callers needing concurrency open
/// multiple connections (matches the per-command CLI usage pattern).
/// </para>
/// </remarks>
internal sealed class IpcClient : IIpcClient
{
    private readonly Stream _stream;
    private readonly bool _ownsStream;
    private readonly SemaphoreSlim _writeMutex = new(1, 1);
    /// <summary>
    /// In-flight gate. a single <see cref="IpcClient"/>
    /// serializes one operation at a time; concurrent callers receive a clear
    /// <see cref="InvalidOperationException"/> rather than corrupted shared
    /// reader state.
    /// </summary>
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    /// <summary>
    /// Connection-level CTS — fired on <see cref="DisposeAsync"/> (and used to
    /// abort blocked reads when the per-request token is cancelled, which
    /// would otherwise leave the framer enumerator stuck mid-MoveNextAsync).
    /// </summary>
    private readonly CancellationTokenSource _connectionCts;
    private readonly IAsyncEnumerator<ReadOnlyMemory<byte>> _frames;
    private bool _disposed;

    private IpcClient(Stream stream, bool ownsStream)
    {
        _stream = stream;
        _ownsStream = ownsStream;
        _connectionCts = new CancellationTokenSource();
        // The frame enumerator is bound to the connection-level token so
        // disposing the client unblocks any pending MoveNextAsync. Per-request
        // cancellation is layered on top via PumpReadAsync (below) which
        // closes the underlying stream when the per-call token fires —
        // guaranteeing reads unblock even when the underlying transport (e.g.
        // NamedPipeClientStream) does not honour cancellation tokens directly.
        _frames = NdjsonFramer.ReadFramesAsync(_stream, _connectionCts.Token).GetAsyncEnumerator(_connectionCts.Token);
    }

    /// <summary>
    /// Wraps an already-connected duplex stream. Test seam — production code
    /// uses transport-specific helpers (named-pipe / UDS).
    /// The handshake exchange happens inline.
    /// </summary>
    public static async Task<IpcClient> WrapStream(
        Stream stream,
        string clientAppVersion,
        bool ownsStream = true,
        CancellationToken cancellationToken = default)
        => await WrapStream(
            stream,
            clientAppVersion,
            ProtocolVersion.Current,
            ownsStream,
            cancellationToken).ConfigureAwait(false);

    internal static async Task<IpcClient> WrapStream(
        Stream stream,
        string clientAppVersion,
        int protocolVersion,
        bool ownsStream = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentException.ThrowIfNullOrEmpty(clientAppVersion);
        ArgumentOutOfRangeException.ThrowIfLessThan(protocolVersion, 1);

        var client = new IpcClient(stream, ownsStream);
        try
        {
            await client.HandshakeAsync(clientAppVersion, protocolVersion, cancellationToken).ConfigureAwait(false);
            return client;
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Sends a <see cref="DaemonHandshakeMessage"/> from the client side and
    /// reads back the daemon's reply, validating the requested protocol
    /// version. App-version mismatch is a soft warning that we surface via
    /// <see cref="ServerAppVersion"/>; protocol-version mismatch throws
    /// <see cref="DaemonProtocolVersionMismatchException"/>.
    /// </summary>
    private async Task HandshakeAsync(
        string clientAppVersion,
        int protocolVersion,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var cancelRegistration = RegisterCancellationTearDown(cancellationToken, closeStream: _ownsStream);
        var clientHandshake = new DaemonHandshakeMessage(
            HandshakeRoles.Client,
            protocolVersion,
            clientAppVersion);

        try
        {
            await SendAsync(clientHandshake, IpcJsonContext.Default.IpcMessage, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested &&
                                   ex is ObjectDisposedException or DaemonUnreachableException)
        {
            throw new OperationCanceledException(null, ex, cancellationToken);
        }

        var reply = await ReadOneAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (reply is null)
        {
            throw new DaemonUnreachableException("Daemon closed the connection during handshake.");
        }

        if (reply is not DaemonHandshakeMessage serverHandshake)
        {
            throw new DaemonUnreachableException(
                $"Daemon sent an unexpected message before handshake (got '{reply.GetType().Name}').");
        }

        if (serverHandshake.Role != HandshakeRoles.Server)
        {
            throw new DaemonUnreachableException(
                $"Daemon handshake role was '{serverHandshake.Role}', expected '{HandshakeRoles.Server}'.");
        }

        if (serverHandshake.ProtocolVersion != protocolVersion)
        {
            throw new DaemonProtocolVersionMismatchException(
            expectedVersion: protocolVersion,
                actualVersion: serverHandshake.ProtocolVersion);
        }

        ServerAppVersion = serverHandshake.AppVersion;
        SupportsResponsesOwnership = serverHandshake.SupportsResponsesOwnership;
    }

    /// <summary>
    /// App version reported by the daemon during handshake. Populated after
    /// <see cref="WrapStream"/> returns; used by the gateway to surface a
    /// soft warning when CLI and daemon app versions differ at the same
    /// protocol version.
    /// </summary>
    public string ServerAppVersion { get; private set; } = string.Empty;
    public bool SupportsResponsesOwnership { get; private set; }

    /// <inheritdoc />
    public async Task<TResponse> RequestAsync<TArgs, TResponse>(
        string opId,
        TArgs args,
        JsonTypeInfo<TArgs> argsTypeInfo,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(opId);
        ArgumentNullException.ThrowIfNull(argsTypeInfo);
        ArgumentNullException.ThrowIfNull(responseTypeInfo);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await AcquireOperationGateAsync(opId, cancellationToken).ConfigureAwait(false);
        // Register a stream-tear cancellation hook BEFORE we send the request
        // so the per-request token unblocks pending reads even if the
        // underlying transport (named pipes / UDS) ignores tokens directly.
        using var cancelRegistration = RegisterCancellationTearDown(cancellationToken);
        try
        {
            var correlationId = Guid.NewGuid().ToString("N");
            var argsJson = JsonSerializer.SerializeToElement(args, argsTypeInfo);

            var request = new IpcRequest(opId, argsJson) { CorrelationId = correlationId };
            await SendAsync(request, IpcJsonContext.Default.IpcMessage, cancellationToken).ConfigureAwait(false);

            // Pump messages until we see one with our correlation id. Drop progress /
            // stream events for unary ops (callers wanting them use RequestStreamAsync).
            while (true)
            {
                var msg = await ReadOneAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new DaemonUnreachableException(
                        $"Daemon closed the connection while awaiting response to op '{opId}'.");

                if (!string.Equals(msg.CorrelationId, correlationId, StringComparison.Ordinal))
                {
                    continue; // out-of-band server-initiated message; ignore.
                }

                switch (msg)
                {
                    case IpcResponse response:
                        // A literal JSON `null` is a legitimate response payload
                        // for ops whose contract is `T?` (e.g. `model.info` returns
                        // null for unknown models). Surface it as default(TResponse)
                        // so the caller's nullable signature carries the meaning
                        // instead of being masked as an InternalError further up.
                        if (response.Result.ValueKind == JsonValueKind.Null)
                        {
                            if (CanReturnNull<TResponse>())
                            {
                                return default!;
                            }

                            throw new InvalidOperationException(
                                $"Daemon returned null result for op '{opId}'.");
                        }
                        return JsonSerializer.Deserialize(response.Result, responseTypeInfo)
                            ?? throw new InvalidOperationException(
                                $"Daemon returned null result for op '{opId}'.");
                    case IpcError error:
                        throw MapErrorToException(error);
                    case IpcProgress:
                    case IpcStreamEvent:
                        continue; // ignore for unary path
                    default:
                        throw new DaemonUnreachableException(
                            $"Unexpected message kind '{msg.GetType().Name}' for op '{opId}'.");
                }
            }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    /// <inheritdoc />
    public IAsyncEnumerable<IpcMessage> RequestStreamAsync<TArgs>(
        string opId,
        TArgs args,
        JsonTypeInfo<TArgs> argsTypeInfo,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(opId);
        ArgumentNullException.ThrowIfNull(argsTypeInfo);
        return RequestStreamCoreAsync(opId, args, argsTypeInfo, cancellationToken);
    }

    private async IAsyncEnumerable<IpcMessage> RequestStreamCoreAsync<TArgs>(
        string opId,
        TArgs args,
        JsonTypeInfo<TArgs> argsTypeInfo,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        await AcquireOperationGateAsync(opId, cancellationToken).ConfigureAwait(false);
        using var cancelRegistration = RegisterCancellationTearDown(cancellationToken);
        try
        {
            var correlationId = Guid.NewGuid().ToString("N");
            var argsJson = JsonSerializer.SerializeToElement(args, argsTypeInfo);

            var request = new IpcRequest(opId, argsJson) { CorrelationId = correlationId };
            await SendAsync(request, IpcJsonContext.Default.IpcMessage, cancellationToken).ConfigureAwait(false);

            while (true)
            {
                var msg = await ReadOneAsync(cancellationToken).ConfigureAwait(false);
                if (msg is null)
                {
                    throw new DaemonUnreachableException(
                        $"Daemon closed the connection mid-stream for op '{opId}'. The daemon may have exited unexpectedly while processing this request. Check 'foundry server logs' for the daemon's last output.",
                        hint: "Run 'foundry server status' to inspect, or 'foundry server logs' for details.");
                }

                if (!string.Equals(msg.CorrelationId, correlationId, StringComparison.Ordinal))
                {
                    continue;
                }

                yield return msg;

                // Terminating kinds end the stream cleanly.
                if (msg is IpcResponse)
                {
                    yield break;
                }
                if (msg is IpcError error)
                {
                    throw MapErrorToException(error);
                }
            }
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private async Task AcquireOperationGateAsync(string opId, CancellationToken cancellationToken)
    {
        if (!await _operationGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidOperationException(
                $"IpcClient already has an in-flight operation; concurrent requests on a single connection are not supported (attempted op '{opId}').");
        }
    }

    /// <summary>
    /// Wires per-request cancellation to a stream-tear: when the caller
    /// cancels their token, we close the underlying transport so any pending
    /// <see cref="ReadOneAsync"/> unblocks. Without this hop, NamedPipeClientStream
    /// (and `NetworkStream` over a UDS) would happily ignore the cancellation
    /// token and block until the daemon eventually replies.
    /// </summary>
    private IDisposable RegisterCancellationTearDown(CancellationToken cancellationToken, bool closeStream = true)
    {
        if (!cancellationToken.CanBeCanceled)
        {
            return EmptyDisposable.Instance;
        }
        return cancellationToken.Register(() =>
        {
            // Best-effort: cancel the connection-level CTS so the framer's
            // MoveNextAsync throws OperationCanceledException; close the
            // stream as a hard fallback for transports that ignore tokens.
            try { _connectionCts.Cancel(); } catch (ObjectDisposedException) { }
            if (closeStream)
            {
                try { _stream.Close(); } catch { /* best-effort */ }
            }
        });
    }

    private sealed class EmptyDisposable : IDisposable
    {
        public static readonly EmptyDisposable Instance = new();
        public void Dispose() { }
    }

    private static FoundryException MapErrorToException(IpcError error) => IpcErrorMapping.ToException(error);

    private static DaemonState ParseStateOrDefault(JsonElement payload, DaemonState fallback)
        => IpcErrorMapping.ParseStateOrDefault(payload, fallback);

    private static bool CanReturnNull<T>() =>
        !typeof(T).IsValueType || Nullable.GetUnderlyingType(typeof(T)) is not null;

    private async Task SendAsync(IpcMessage message, JsonTypeInfo<IpcMessage> typeInfo, CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, typeInfo);

        await _writeMutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await NdjsonFramer.WriteFrameAsync(_stream, bytes, cancellationToken).ConfigureAwait(false);
            await _stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new DaemonUnreachableException("IPC transport write failed.", innerException: ex);
        }
        finally
        {
            _writeMutex.Release();
        }
    }

    private async Task<IpcMessage?> ReadOneAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!await _frames.MoveNextAsync().ConfigureAwait(false))
            {
                return null;
            }

            var raw = _frames.Current;
            return JsonSerializer.Deserialize(raw.Span, IpcJsonContext.Default.IpcMessage);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Per-request token fired — surface as cancellation.
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (_connectionCts.IsCancellationRequested && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested == false && _disposed)
        {
            // Disposed mid-read; surface as transport closed so callers see
            // a deterministic shape.
            throw new DaemonUnreachableException("IPC client was disposed.");
        }
        catch (ObjectDisposedException) when (cancellationToken.IsCancellationRequested)
        {
            // Stream torn down by the cancellation hook — re-shape as cancellation.
            throw new OperationCanceledException(cancellationToken);
        }
        catch (IOException ex) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(null, ex, cancellationToken);
        }
        catch (IOException ex)
        {
            throw new DaemonUnreachableException("IPC transport read failed.", innerException: ex);
        }
        catch (JsonException ex)
        {
            throw new DaemonUnreachableException("IPC transport produced malformed JSON.", innerException: ex);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        try { _connectionCts.Cancel(); } catch (ObjectDisposedException) { }

        try
        {
            await _frames.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // best-effort
        }

        _writeMutex.Dispose();
        _operationGate.Dispose();
        _connectionCts.Dispose();

        if (_ownsStream)
        {
            await _stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
