// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Errors;
using Foundry.DaemonClient.Ipc;

namespace Foundry.DaemonClient.Tests.Ipc;

// Source-gen contexts must be top-level (not nested) so the generator can
// emit the partial implementation.
[JsonSerializable(typeof(IpcClientTests.StatusArgs))]
[JsonSerializable(typeof(IpcClientTests.StatusResponse))]
[JsonSerializable(typeof(IpcClientTests.DownloadArgs))]
[JsonSerializable(typeof(int))]
internal sealed partial class IpcClientTestJsonContext : JsonSerializerContext
{
}

[Trait("Category", "Unit")]
public class IpcClientTests
{
    // ---- Op DTOs -------------------------------------------------------

    public sealed record StatusArgs;
    public sealed record StatusResponse(string State, int Pid);

    public sealed record DownloadArgs(string ModelId);

    private static readonly JsonTypeInfo<StatusArgs> StatusArgsInfo = IpcClientTestJsonContext.Default.StatusArgs;
    private static readonly JsonTypeInfo<StatusResponse> StatusResponseInfo = IpcClientTestJsonContext.Default.StatusResponse;
    private static readonly JsonTypeInfo<DownloadArgs> DownloadArgsInfo = IpcClientTestJsonContext.Default.DownloadArgs;
    private static readonly JsonTypeInfo<int> Int32Info = IpcClientTestJsonContext.Default.Int32;

    // ---- Helpers -------------------------------------------------------

    private static async Task<IpcClient> ConnectAsync(
        Stream clientStream,
        Stream serverStream,
        string serverAppVersion = "test-1.0.0",
        int serverProtocolVersion = ProtocolVersion.Current,
        bool sendServerHandshake = true,
        bool supportsResponsesOwnership = false,
        CancellationToken cancellationToken = default)
    {
        // Server-side handshake reply pump runs concurrently with the
        // client's WrapStream call, which sends the client handshake first
        // and then awaits the server's reply.
        Task serverHandshakeTask;
        if (sendServerHandshake)
        {
            serverHandshakeTask = RespondHandshakeAsync(
                serverStream, serverProtocolVersion, serverAppVersion, supportsResponsesOwnership, cancellationToken);
        }
        else
        {
            serverHandshakeTask = Task.CompletedTask;
        }

        var client = await IpcClient.WrapStream(clientStream, "client-1.0.0", ownsStream: true, cancellationToken);
        await serverHandshakeTask;
        return client;
    }

    private static async Task RespondHandshakeAsync(
        Stream serverStream, int protocolVersion, string appVersion, bool supportsResponsesOwnership,
        CancellationToken cancellationToken)
    {
        // Read one frame (the client's handshake) and reply with ours.
        await using var enumerator = NdjsonFramer.ReadFramesAsync(serverStream, cancellationToken).GetAsyncEnumerator(cancellationToken);
        if (!await enumerator.MoveNextAsync())
        {
            return;
        }
        var serverHs = new DaemonHandshakeMessage(HandshakeRoles.Server, protocolVersion, appVersion)
        {
            SupportsResponsesOwnership = supportsResponsesOwnership,
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes<IpcMessage>(serverHs, IpcJsonContext.Default.IpcMessage);
        await NdjsonFramer.WriteFrameAsync(serverStream, bytes, cancellationToken);
        await serverStream.FlushAsync(cancellationToken);
    }

    private static async Task<IpcRequest> ReadRequestAsync(Stream serverStream, CancellationToken cancellationToken = default)
    {
        await using var enumerator = NdjsonFramer.ReadFramesAsync(serverStream, cancellationToken).GetAsyncEnumerator(cancellationToken);
        if (!await enumerator.MoveNextAsync())
        {
            throw new InvalidOperationException("Expected a request frame.");
        }
        var msg = JsonSerializer.Deserialize(enumerator.Current.Span, IpcJsonContext.Default.IpcMessage);
        return msg as IpcRequest ?? throw new InvalidOperationException($"Expected IpcRequest, got {msg?.GetType().Name}.");
    }

    private static async Task SendAsync(Stream serverStream, IpcMessage message, CancellationToken cancellationToken = default)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, IpcJsonContext.Default.IpcMessage);
        await NdjsonFramer.WriteFrameAsync(serverStream, bytes, cancellationToken);
        await serverStream.FlushAsync(cancellationToken);
    }

    // ---- Handshake -----------------------------------------------------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WrapStream_completes_with_or_without_responses_ownership(bool supportsResponsesOwnership)
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();

        await using var client = await ConnectAsync(clientStream, serverStream, serverAppVersion: "daemon-9.9.9",
            supportsResponsesOwnership: supportsResponsesOwnership);

        Assert.Equal("daemon-9.9.9", client.ServerAppVersion);
        Assert.Equal(supportsResponsesOwnership, client.SupportsResponsesOwnership);
    }

    [Fact]
    public async Task WrapStream_throws_DaemonProtocolVersionMismatch_on_version_skew()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();

        var ex = await Assert.ThrowsAsync<DaemonProtocolVersionMismatchException>(async () =>
            await ConnectAsync(clientStream, serverStream, serverProtocolVersion: ProtocolVersion.Current + 1));

        Assert.Equal(ProtocolVersion.Current, ex.ExpectedVersion);
        Assert.Equal(ProtocolVersion.Current + 1, ex.ActualVersion);
    }

    [Fact]
    public async Task WrapStream_throws_DaemonUnreachable_when_server_closes_during_handshake()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        // Close server before sending handshake reply.
        serverStream.Dispose();

        await Assert.ThrowsAsync<DaemonUnreachableException>(async () =>
            await IpcClient.WrapStream(clientStream, "client-1.0.0"));
    }

    [Fact]
    public async Task WrapStream_cancels_when_server_does_not_reply_to_handshake()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var server = serverStream;
        using var cancellation = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var connect = IpcClient.WrapStream(clientStream, "client-1.0.0", cancellationToken: cancellation.Token);

        await using var frames = NdjsonFramer.ReadFramesAsync(server, deadline.Token).GetAsyncEnumerator(deadline.Token);
        Assert.True(await frames.MoveNextAsync());
        cancellation.Cancel();

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => connect.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    // ---- Request / Response --------------------------------------------

    [Fact]
    public async Task RequestAsync_serializes_args_and_deserializes_response()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var client = await ConnectAsync(clientStream, serverStream);

        var request = ReadRequestAsync(serverStream);
        var clientCall = client.RequestAsync("daemon.status", new StatusArgs(), StatusArgsInfo, StatusResponseInfo);

        var receivedRequest = await request;
        Assert.Equal("daemon.status", receivedRequest.OpId);
        Assert.False(string.IsNullOrEmpty(receivedRequest.CorrelationId));

        var responseElement = JsonSerializer.SerializeToElement(new StatusResponse("ready", 1234), StatusResponseInfo);
        await SendAsync(serverStream, new IpcResponse("daemon.status", responseElement) { CorrelationId = receivedRequest.CorrelationId });

        var result = await clientCall;
        Assert.Equal("ready", result.State);
        Assert.Equal(1234, result.Pid);
    }

    [Fact]
    public async Task RequestAsync_returns_null_for_literal_null_response_payload()
    {
        // Regression: ops like `model.info` legitimately return null (model not
        // found). The client must surface that as a null TResponse so callers
        // can act on it. Before the fix, a literal JSON `null` was rewrapped as
        // InvalidOperationException("Daemon returned null result ...") which
        // ErrorClassifier then surfaced as a generic "internal error".
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var client = await ConnectAsync(clientStream, serverStream);

        var request = ReadRequestAsync(serverStream);
        var clientCall = client.RequestAsync<StatusArgs, StatusResponse?>(
            "model.info",
            new StatusArgs(),
            StatusArgsInfo,
            StatusResponseInfo!);

        var receivedRequest = await request;
        var nullElement = JsonDocument.Parse("null").RootElement;
        await SendAsync(serverStream, new IpcResponse("model.info", nullElement) { CorrelationId = receivedRequest.CorrelationId });

        var result = await clientCall;
        Assert.Null(result);
    }

    [Fact]
    public async Task RequestAsync_throws_for_literal_null_response_payload_when_response_cannot_be_null()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var client = await ConnectAsync(clientStream, serverStream);

        var request = ReadRequestAsync(serverStream);
        var clientCall = client.RequestAsync("daemon.pid", new StatusArgs(), StatusArgsInfo, Int32Info);

        var receivedRequest = await request;
        var nullElement = JsonDocument.Parse("null").RootElement;
        await SendAsync(serverStream, new IpcResponse("daemon.pid", nullElement) { CorrelationId = receivedRequest.CorrelationId });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () => await clientCall);
        Assert.Equal("Daemon returned null result for op 'daemon.pid'.", ex.Message);
    }

    [Fact]
    public async Task RequestStreamAsync_throws_actionable_message_when_frames_end_mid_stream()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var client = await ConnectAsync(clientStream, serverStream);

        await using var enumerator = client.RequestStreamAsync("chat.complete", new StatusArgs(), StatusArgsInfo)
            .GetAsyncEnumerator();
        var requestTask = ReadRequestAsync(serverStream);

        var firstMove = enumerator.MoveNextAsync().AsTask();
        await requestTask;
        serverStream.Dispose();

        var ex = await Assert.ThrowsAsync<DaemonUnreachableException>(async () => await firstMove);
        Assert.Contains("may have exited unexpectedly", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("foundry server logs", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RequestAsync_drops_progress_messages_on_unary_path()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var client = await ConnectAsync(clientStream, serverStream);

        var clientCall = client.RequestAsync("daemon.status", new StatusArgs(), StatusArgsInfo, StatusResponseInfo);
        var request = await ReadRequestAsync(serverStream);

        // Send progress before the response — client should ignore it.
        await SendAsync(serverStream, new IpcProgress("daemon.status", "start", 0.0, "starting", JsonDocument.Parse("null").RootElement) { CorrelationId = request.CorrelationId });
        await SendAsync(serverStream, new IpcProgress("daemon.status", "mid", 0.5, "halfway", JsonDocument.Parse("null").RootElement) { CorrelationId = request.CorrelationId });

        var responseElement = JsonSerializer.SerializeToElement(new StatusResponse("ready", 1), StatusResponseInfo);
        await SendAsync(serverStream, new IpcResponse("daemon.status", responseElement) { CorrelationId = request.CorrelationId });

        var result = await clientCall;
        Assert.Equal("ready", result.State);
    }

    [Fact]
    public async Task RequestAsync_ignores_messages_with_unknown_correlation_id()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var client = await ConnectAsync(clientStream, serverStream);

        var clientCall = client.RequestAsync("daemon.status", new StatusArgs(), StatusArgsInfo, StatusResponseInfo);
        var request = await ReadRequestAsync(serverStream);

        // Server-initiated message with a different correlation id.
        var responseElement = JsonSerializer.SerializeToElement(new StatusResponse("nope", 0), StatusResponseInfo);
        await SendAsync(serverStream, new IpcResponse("daemon.status", responseElement) { CorrelationId = "out-of-band-correlation" });

        // Real response.
        var realResponse = JsonSerializer.SerializeToElement(new StatusResponse("ready", 7), StatusResponseInfo);
        await SendAsync(serverStream, new IpcResponse("daemon.status", realResponse) { CorrelationId = request.CorrelationId });

        var result = await clientCall;
        Assert.Equal("ready", result.State);
        Assert.Equal(7, result.Pid);
    }

    // ---- Error mapping -------------------------------------------------

    [Fact]
    public async Task RequestAsync_maps_DaemonNotReady_error_to_DaemonNotReadyException()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var client = await ConnectAsync(clientStream, serverStream);

        var call = client.RequestAsync("daemon.status", new StatusArgs(), StatusArgsInfo, StatusResponseInfo);
        var request = await ReadRequestAsync(serverStream);

        var payload = JsonDocument.Parse("{\"state\":\"initializing\"}").RootElement;
        await SendAsync(serverStream, new IpcError("daemon.status", IpcErrorKinds.DaemonNotReady, "Initializing", payload) { CorrelationId = request.CorrelationId });

        var ex = await Assert.ThrowsAsync<DaemonNotReadyException>(async () => await call);
        Assert.Equal(DaemonState.Initializing, ex.State);
    }

    [Fact]
    public async Task RequestAsync_maps_DaemonShuttingDown_error()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var client = await ConnectAsync(clientStream, serverStream);

        var call = client.RequestAsync("daemon.status", new StatusArgs(), StatusArgsInfo, StatusResponseInfo);
        var request = await ReadRequestAsync(serverStream);

        await SendAsync(serverStream, new IpcError("daemon.status", IpcErrorKinds.DaemonShuttingDown, "draining", JsonDocument.Parse("null").RootElement) { CorrelationId = request.CorrelationId });

        await Assert.ThrowsAsync<DaemonShuttingDownException>(async () => await call);
    }

    [Fact]
    public async Task RequestAsync_maps_DaemonStartupFailed_error_with_diagnostic_payload()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var client = await ConnectAsync(clientStream, serverStream);

        var call = client.RequestAsync("daemon.status", new StatusArgs(), StatusArgsInfo, StatusResponseInfo);
        var request = await ReadRequestAsync(serverStream);

        var payload = JsonDocument.Parse("{\"diagnostic\":\"Could not bind port 5273.\"}").RootElement;
        await SendAsync(serverStream, new IpcError("daemon.status", IpcErrorKinds.DaemonStartupFailed, "fallback message", payload) { CorrelationId = request.CorrelationId });

        var ex = await Assert.ThrowsAsync<DaemonStartupFailedException>(async () => await call);
        Assert.Contains("Could not bind port 5273.", ex.Message);
    }

    [Fact]
    public async Task RequestAsync_maps_unknown_error_kind_to_ServerException()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var client = await ConnectAsync(clientStream, serverStream);

        var call = client.RequestAsync("daemon.status", new StatusArgs(), StatusArgsInfo, StatusResponseInfo);
        var request = await ReadRequestAsync(serverStream);

        await SendAsync(serverStream, new IpcError("daemon.status", "some.unknown.kind", "boom", JsonDocument.Parse("null").RootElement) { CorrelationId = request.CorrelationId });

        var ex = await Assert.ThrowsAsync<ServerException>(async () => await call);
        Assert.Contains("some.unknown.kind", ex.Message);
        Assert.Contains("boom", ex.Message);
    }

    [Fact]
    public async Task RequestAsync_throws_DaemonUnreachable_when_server_closes_mid_request()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var client = await ConnectAsync(clientStream, serverStream);

        var call = client.RequestAsync("daemon.status", new StatusArgs(), StatusArgsInfo, StatusResponseInfo);
        await ReadRequestAsync(serverStream);
        serverStream.Dispose();

        await Assert.ThrowsAsync<DaemonUnreachableException>(async () => await call);
    }

    // ---- Streaming -----------------------------------------------------

    [Fact]
    public async Task RequestStreamAsync_yields_progress_and_terminating_response()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var client = await ConnectAsync(clientStream, serverStream);

        // Start the enumeration; client sends the request lazily on first MoveNextAsync.
        var enumerator = client.RequestStreamAsync("model.download", new DownloadArgs("phi-4"), DownloadArgsInfo).GetAsyncEnumerator();

        // Pump the request and respond with two progress + one response on a background task.
        var serverPump = Task.Run(async () =>
        {
            var request = await ReadRequestAsync(serverStream);

            await SendAsync(serverStream, new IpcProgress("model.download", "downloading", 0.25, null, JsonDocument.Parse("null").RootElement) { CorrelationId = request.CorrelationId });
            await SendAsync(serverStream, new IpcProgress("model.download", "downloading", 0.75, null, JsonDocument.Parse("null").RootElement) { CorrelationId = request.CorrelationId });

            var statusEl = JsonSerializer.SerializeToElement(new StatusResponse("downloaded", 0), StatusResponseInfo);
            await SendAsync(serverStream, new IpcResponse("model.download", statusEl) { CorrelationId = request.CorrelationId });
        });

        var collected = new List<IpcMessage>();
        try
        {
            while (await enumerator.MoveNextAsync())
            {
                collected.Add(enumerator.Current);
            }
        }
        finally
        {
            await enumerator.DisposeAsync();
        }
        await serverPump;

        Assert.Equal(3, collected.Count);
        Assert.IsType<IpcProgress>(collected[0]);
        Assert.IsType<IpcProgress>(collected[1]);
        Assert.IsType<IpcResponse>(collected[2]);
    }

    [Fact]
    public async Task RequestStreamAsync_throws_when_terminating_message_is_an_error()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var client = await ConnectAsync(clientStream, serverStream);

        var enumerator = client.RequestStreamAsync("model.download", new DownloadArgs("bad"), DownloadArgsInfo).GetAsyncEnumerator();

        var serverPump = Task.Run(async () =>
        {
            var request = await ReadRequestAsync(serverStream);
            await SendAsync(serverStream, new IpcError("model.download", IpcErrorKinds.OpHandlerFailed, "disk full", JsonDocument.Parse("null").RootElement) { CorrelationId = request.CorrelationId });
        });

        await Assert.ThrowsAsync<ServerException>(async () =>
        {
            try
            {
                while (await enumerator.MoveNextAsync())
                {
                    // drain
                }
            }
            finally
            {
                await enumerator.DisposeAsync();
            }
        });

        await serverPump;
    }
}
