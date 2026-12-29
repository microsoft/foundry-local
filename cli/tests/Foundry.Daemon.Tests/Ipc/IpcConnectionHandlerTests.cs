// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.IO.Pipes;
using System.Text.Json;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Ipc;
using Foundry.Daemon.Sdk;
using NSubstitute;
using Pipe = System.IO.Pipelines.Pipe;

namespace Foundry.Daemon.Tests.Ipc;

[Trait("Category", "Unit")]
public class IpcConnectionHandlerTests
{
    private sealed class StubStateProvider : IDaemonStateProvider
    {
        public DaemonState CurrentState { get; set; } = DaemonState.Ready;
        public string? StartupFailureDiagnostic { get; set; }
    }

    private sealed class CallbackOnDisposeTimer(TimerCallback callback, object? state) : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();

        public void Dispose() => callback(state);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static IpcDispatcher BuildDispatcherWithEcho(IDaemonStateProvider state, string opId = IpcOpRegistry.DaemonStatus)
    {
        var dispatcher = new IpcDispatcher(state);
        dispatcher.RegisterHandler(opId, async (req, ch, ct) =>
        {
            await ch.SendResponseAsync(req.CorrelationId, req.OpId, JsonDocument.Parse("{\"echoed\":true}").RootElement, ct);
        });
        return dispatcher;
    }

    private static async Task<DaemonHandshakeMessage> ReceiveHandshakeAsync(Stream s, CancellationToken ct = default)
    {
        await using var enumerator = NdjsonFramer.ReadFramesAsync(s, ct).GetAsyncEnumerator(ct);
        Assert.True(await enumerator.MoveNextAsync(), "Expected handshake frame.");
        var msg = JsonSerializer.Deserialize(enumerator.Current.Span, IpcJsonContext.Default.IpcMessage);
        return Assert.IsType<DaemonHandshakeMessage>(msg);
    }

    private static async Task SendAsync(Stream s, IpcMessage msg, CancellationToken ct = default)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(msg, IpcJsonContext.Default.IpcMessage);
        await NdjsonFramer.WriteFrameAsync(s, bytes, ct);
        await s.FlushAsync(ct);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task Disconnect_or_pipelining_cancels_embedding_and_releases_model_operation(
        bool namedPipe, bool shutdown, bool pipeline)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Stream clientStream;
        Stream serverStream;
        if (namedPipe)
        {
            var pipeName = Guid.NewGuid().ToString("N");
            var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            clientStream = client;
            serverStream = server;
            await Task.WhenAll(server.WaitForConnectionAsync(cts.Token), client.ConnectAsync(cts.Token));
        }
        else
        {
            (clientStream, serverStream) = DuplexPipePair.Create();
        }
        await using var clientLifetime = clientStream;
        await using var serverLifetime = serverStream;

        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ResolveModelIdAsync("embedding", Arg.Any<CancellationToken>()).Returns("embedding-cpu:1");
        var backend = Substitute.For<IEmbeddingService>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.GenerateAsync("embedding-cpu:1", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                var token = call.ArgAt<CancellationToken>(2);
                using var registration = token.Register(() => canceled.TrySetResult());
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return new EmbeddingResult("embedding-cpu:1", [new[] { 1f }], 1, 1);
            });
        await using var embeddings = new EmbeddingService(catalog, backend);
        await using var audio = new AudioService(Substitute.For<ICatalogProvider>());
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        await using var sessions = SdkHandlerRegistration.RegisterAll(
            dispatcher, catalog, Substitute.For<IChatService>(), audio, embeddings: embeddings);
        var handler = new IpcConnectionHandler(serverStream, ownsStream: false, dispatcher, "daemon-test");
        var serverTask = handler.RunAsync(cts.Token);
        try
        {
            await SendAsync(clientStream, new DaemonHandshakeMessage(
                HandshakeRoles.Client, ProtocolVersion.Current, "client-test"), cts.Token);
            _ = await ReceiveHandshakeAsync(clientStream, cts.Token);
            await SendAsync(clientStream, new IpcRequest(IpcOps.EmbeddingGenerate,
                JsonSerializer.SerializeToElement(new EmbeddingGenerateArgs("embedding", ["hello"]),
                    SdkHandlersJsonContext.Default.EmbeddingGenerateArgs)), cts.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

            var unloaded = false;
            var close = shutdown
                ? embeddings.CloseAllAsync(cts.Token)
                : embeddings.CloseModelAsync("embedding-cpu:1",
                    _ => { unloaded = true; return Task.CompletedTask; }, cts.Token);
            Assert.False(close.IsCompleted);

            if (pipeline)
            {
                await SendAsync(clientStream, new IpcRequest(IpcOps.DaemonStatus,
                    JsonElementHelpers.EmptyObjectElement), cts.Token);
            }
            else
            {
                Assert.False(canceled.Task.IsCompleted);
                clientStream.Dispose();
            }

            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await close.WaitAsync(TimeSpan.FromSeconds(5));
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(!shutdown, unloaded);
            Assert.False(cts.IsCancellationRequested);
        }
        finally
        {
            await cts.CancelAsync();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Next_request_after_terminal_response_waits_for_previous_handler_to_return()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var clientLifetime = clientStream;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<string>();
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        dispatcher.RegisterHandler(IpcOps.DaemonStatus, async (request, channel, token) =>
        {
            calls.Add(request.CorrelationId);
            await channel.SendResponseAsync(request.CorrelationId, request.OpId,
                JsonElementHelpers.EmptyObjectElement, token);
            if (request.CorrelationId == "first")
            {
                started.TrySetResult();
                await release.Task.WaitAsync(token);
            }
        });
        var handler = new IpcConnectionHandler(serverStream, ownsStream: true, dispatcher, "daemon-test");
        var serverTask = handler.RunAsync(cts.Token);
        try
        {
            await SendAsync(clientStream, new DaemonHandshakeMessage(
                HandshakeRoles.Client, ProtocolVersion.Current, "client-test"), cts.Token);
            _ = await ReceiveHandshakeAsync(clientStream, cts.Token);
            await SendAsync(clientStream, new IpcRequest(IpcOps.DaemonStatus,
                JsonElementHelpers.EmptyObjectElement)
            { CorrelationId = "first" }, cts.Token);
            await started.Task.WaitAsync(cts.Token);
            await using var frames = NdjsonFramer.ReadFramesAsync(clientStream, cts.Token).GetAsyncEnumerator(cts.Token);
            Assert.True(await frames.MoveNextAsync());
            var first = Assert.IsType<IpcResponse>(
                JsonSerializer.Deserialize(frames.Current.Span, IpcJsonContext.Default.IpcMessage));
            Assert.Equal("first", first.CorrelationId);
            await SendAsync(clientStream, new IpcRequest(IpcOps.DaemonStatus,
                JsonElementHelpers.EmptyObjectElement)
            { CorrelationId = "second" }, cts.Token);
            Assert.Equal(new[] { "first" }, calls);
            release.TrySetResult();

            Assert.True(await frames.MoveNextAsync());
            var second = Assert.IsType<IpcResponse>(
                JsonSerializer.Deserialize(frames.Current.Span, IpcJsonContext.Default.IpcMessage));
            Assert.Equal("second", second.CorrelationId);
            Assert.Equal(new[] { "first", "second" }, calls);
        }
        finally
        {
            await cts.CancelAsync();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Late_handshake_timer_callback_does_not_cancel_established_connection()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var clientLifetime = clientStream;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var clock = Substitute.For<TimeProvider>();
        // Model a queued expiration during the handoff to the request loop.
        clock.CreateTimer(Arg.Any<TimerCallback>(), Arg.Any<object?>(), Arg.Any<TimeSpan>(), Arg.Any<TimeSpan>())
            .Returns(call => new CallbackOnDisposeTimer(call.Arg<TimerCallback>(), call.ArgAt<object?>(1)));

        var dispatcher = BuildDispatcherWithEcho(new StubStateProvider());
        var handler = new IpcConnectionHandler(serverStream, ownsStream: true, dispatcher, "daemon-test-1.0")
        {
            HandshakeTimeProvider = clock,
        };

        await SendAsync(clientStream, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "client-1.0"), cts.Token);
        var serverTask = handler.RunAsync(cts.Token);

        // Read server handshake reply.
        var serverHs = await ReceiveHandshakeAsync(clientStream, cts.Token);
        Assert.Equal(HandshakeRoles.Server, serverHs.Role);
        Assert.Equal("daemon-test-1.0", serverHs.AppVersion);

        await SendAsync(clientStream, new IpcRequest(IpcOpRegistry.DaemonStatus, JsonDocument.Parse("{}").RootElement) { CorrelationId = "abc" }, cts.Token);

        await using var clientFrames = NdjsonFramer.ReadFramesAsync(clientStream, cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await clientFrames.MoveNextAsync());
        var responseMsg = JsonSerializer.Deserialize(clientFrames.Current.Span, IpcJsonContext.Default.IpcMessage);
        var response = Assert.IsType<IpcResponse>(responseMsg);
        Assert.Equal("abc", response.CorrelationId);
        Assert.Equal(IpcOpRegistry.DaemonStatus, response.OpId);

        // Tear down.
        clientStream.Dispose();
        await serverTask;
    }

    [Fact]
    public async Task Server_times_out_while_writing_handshake_reply()
    {
        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var input = new MemoryStream();
        await SendAsync(input, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "client-test"),
            watchdog.Token);
        input.Position = 0;
        // The reply cannot flush until the peer consumes it.
        var output = new Pipe(new System.IO.Pipelines.PipeOptions(pauseWriterThreshold: 1, resumeWriterThreshold: 1));
        await using var stream = new SplitDuplexStream(input, output.Writer.AsStream());
        var handler = new IpcConnectionHandler(stream, ownsStream: true,
            BuildDispatcherWithEcho(new StubStateProvider()), "daemon-test")
        {
            HandshakeTimeout = TimeSpan.FromMilliseconds(500),
        };

        try
        {
            await handler.RunAsync(watchdog.Token).WaitAsync(TimeSpan.FromSeconds(5), watchdog.Token);
            var reply = await output.Reader.ReadAsync(watchdog.Token);
            Assert.True(reply.IsCompleted);
            Assert.False(reply.Buffer.IsEmpty);
            output.Reader.AdvanceTo(reply.Buffer.End);
        }
        finally
        {
            await output.Reader.CompleteAsync();
        }
    }

    [Fact]
    public async Task Server_closes_connection_when_client_handshake_protocol_version_mismatches()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var dispatcher = BuildDispatcherWithEcho(new StubStateProvider());
        var handler = new IpcConnectionHandler(serverStream, ownsStream: true, dispatcher, "daemon-test-1.0");
        var serverTask = handler.RunAsync(cts.Token);

        // Client claims a different protocol version.
        await SendAsync(clientStream, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current + 99, "client-1.0"), cts.Token);

        // Server replies with its own handshake (so the client can see the mismatch),
        // then closes the connection.
        var serverHs = await ReceiveHandshakeAsync(clientStream, cts.Token);
        Assert.Equal(ProtocolVersion.Current, serverHs.ProtocolVersion);

        // No further frames; server has closed.
        await using var clientFrames = NdjsonFramer.ReadFramesAsync(clientStream, cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.False(await clientFrames.MoveNextAsync());

        await serverTask;
    }

    [Fact]
    public async Task Server_drops_malformed_frames_without_tearing_down_connection()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var dispatcher = BuildDispatcherWithEcho(new StubStateProvider());
        var handler = new IpcConnectionHandler(serverStream, ownsStream: true, dispatcher, "daemon-test-1.0");
        var serverTask = handler.RunAsync(cts.Token);

        await SendAsync(clientStream, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "c-1.0"), cts.Token);
        _ = await ReceiveHandshakeAsync(clientStream, cts.Token);

        // Write a malformed JSON frame.
        var bad = System.Text.Encoding.UTF8.GetBytes("not-json");
        await NdjsonFramer.WriteFrameAsync(clientStream, bad, cts.Token);

        // Then write a valid request — expect echoed response.
        await SendAsync(clientStream, new IpcRequest(IpcOpRegistry.DaemonStatus, JsonDocument.Parse("{}").RootElement) { CorrelationId = "still-ok" }, cts.Token);

        await using var clientFrames = NdjsonFramer.ReadFramesAsync(clientStream, cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await clientFrames.MoveNextAsync());
        var msg = JsonSerializer.Deserialize(clientFrames.Current.Span, IpcJsonContext.Default.IpcMessage);
        var response = Assert.IsType<IpcResponse>(msg);
        Assert.Equal("still-ok", response.CorrelationId);

        clientStream.Dispose();
        await serverTask;
    }

    [Fact]
    public async Task Server_returns_DaemonNotReady_error_for_SDK_op_in_Initializing_state()
    {
        var (clientStream, serverStream) = DuplexPipePair.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var stateProvider = new StubStateProvider { CurrentState = DaemonState.Initializing };
        // No handler needed — registry rejection happens before handler lookup.
        var dispatcher = new IpcDispatcher(stateProvider);
        var handler = new IpcConnectionHandler(serverStream, ownsStream: true, dispatcher, "daemon-test-1.0");
        var serverTask = handler.RunAsync(cts.Token);

        await SendAsync(clientStream, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "c-1.0"), cts.Token);
        _ = await ReceiveHandshakeAsync(clientStream, cts.Token);

        await SendAsync(clientStream, new IpcRequest(IpcOpRegistry.CatalogList, JsonDocument.Parse("{}").RootElement) { CorrelationId = "z" }, cts.Token);

        await using var clientFrames = NdjsonFramer.ReadFramesAsync(clientStream, cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await clientFrames.MoveNextAsync());
        var msg = JsonSerializer.Deserialize(clientFrames.Current.Span, IpcJsonContext.Default.IpcMessage);
        var error = Assert.IsType<IpcError>(msg);
        Assert.Equal(IpcErrorKinds.DaemonNotReady, error.ErrorKind);
        Assert.Equal("initializing", error.Payload.GetProperty("state").GetString());

        clientStream.Dispose();
        await serverTask;
    }
}
