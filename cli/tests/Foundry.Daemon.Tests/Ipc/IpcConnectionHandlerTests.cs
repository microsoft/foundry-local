// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Ipc;
using Foundry.Daemon.Sdk;
using Foundry.Daemon.Sdk.Responses;
using Foundry.Daemon.Tests.Sdk;
using Microsoft.Extensions.Logging.Abstractions;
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

    [Fact]
    public async Task Responses_owner_disconnect_drains_its_turn_and_deletes_only_its_roots()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var drainedTurns = 0;
        var roots = 0;
        var responses = Substitute.For<IResponsesService>();
        var session = Substitute.For<IResponsesSession>();
        responses.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(session);
        session.StreamResponseAsync(Arg.Any<IReadOnlyList<ResponseInputTurn>>(), Arg.Any<string?>(),
                Arg.Any<ChatCompletionOptions?>(), Arg.Any<CancellationToken>())
            .Returns(call => StreamTurnAsync(call.ArgAt<string?>(1), call.ArgAt<CancellationToken>(3)));
        var deletes = new System.Collections.Concurrent.ConcurrentQueue<(string, string?)>();
        responses.DeleteResponseAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                call.Arg<CancellationToken>().ThrowIfCancellationRequested();
                deletes.Enqueue((call.ArgAt<string>(0), call.ArgAt<string?>(1)));
                return Task.CompletedTask;
            });
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        await using var audio = new AudioService(new FakeAudioBackend());
        await using var chat = SdkHandlerRegistration.RegisterAll(
            dispatcher, Substitute.For<IModelCatalogService>(), Substitute.For<IChatService>(), audio, responses);

        await using var owner = await OpenPeerAsync(dispatcher, cts.Token);
        await using var otherOwner = await OpenPeerAsync(dispatcher, cts.Token);
        var ownerId = await OpenConversationAsync(owner);
        var otherId = await OpenConversationAsync(otherOwner);
        var root = await CompleteTurnAsync(ownerId, previousId: null);
        var otherRoot = await CompleteTurnAsync(otherId, previousId: null);

        await using (var canceledTurn = await OpenPeerAsync(dispatcher, cts.Token))
        {
            await StartTurnAsync(canceledTurn, ownerId, "block");
            Assert.IsType<IpcStreamEvent>(await canceledTurn.ReadAsync());
        }
        Assert.Empty(deletes);
        Assert.Equal("child", await CompleteTurnAsync(ownerId, root));

        await using var activeTurn = await OpenPeerAsync(dispatcher, cts.Token);
        await StartTurnAsync(activeTurn, ownerId, "block");
        Assert.IsType<IpcStreamEvent>(await activeTurn.ReadAsync());
        await owner.DisposeAsync();
        Assert.Equal(2, Volatile.Read(ref drainedTurns));
        Assert.Equal(IpcErrorKinds.ResponsesOwnerClosed,
            Assert.IsType<IpcError>(await activeTurn.ReadAsync()).ErrorKind);
        Assert.Equal((root, "local"), Assert.Single(deletes));

        var closeArgs = JsonSerializer.SerializeToElement(
            new ResponsesCloseArgs(otherId), SdkHandlersJsonContext.Default.ResponsesCloseArgs);
        await activeTurn.SendRequestAsync(IpcOps.ResponsesClose, closeArgs);
        Assert.Equal(IpcErrorKinds.ResponsesOwnerClosed,
            Assert.IsType<IpcError>(await activeTurn.ReadAsync()).ErrorKind);
        Assert.Equal((root, "local"), Assert.Single(deletes));

        await otherOwner.SendRequestAsync(IpcOps.ResponsesClose, closeArgs);
        Assert.IsType<IpcResponse>(await otherOwner.ReadAsync());
        Assert.Collection(deletes,
            item => Assert.Equal((root, "local"), item),
            item => Assert.Equal((otherRoot, "local"), item));
        await otherOwner.DisposeAsync();
        Assert.Equal(2, deletes.Count);
        await StartTurnAsync(activeTurn, otherId, previousId: null);
        Assert.Equal(IpcErrorKinds.ResponsesOwnerClosed,
            Assert.IsType<IpcError>(await activeTurn.ReadAsync()).ErrorKind);

        async Task<string> OpenConversationAsync(TestPeer peer)
        {
            await peer.SendRequestAsync(IpcOps.ResponsesOpen, JsonElementHelpers.EmptyObjectElement);
            return Assert.IsType<IpcResponse>(await peer.ReadAsync()).Result.GetProperty("owner_id").GetString()!;
        }

        Task StartTurnAsync(TestPeer peer, string id, string? previousId) =>
            peer.SendRequestAsync(IpcOps.ResponsesComplete, JsonSerializer.SerializeToElement(
                new ResponsesCompleteArgs("vision", [], previousId) { OwnerId = id },
                SdkHandlersJsonContext.Default.ResponsesCompleteArgs));

        async Task<string> CompleteTurnAsync(string id, string? previousId)
        {
            await using var turn = await OpenPeerAsync(dispatcher, cts.Token);
            await StartTurnAsync(turn, id, previousId);
            var terminal = Assert.IsType<IpcResponse>(await turn.ReadAsync());
            return JsonSerializer.Deserialize(terminal.Result, SdkHandlersJsonContext.Default.ResponseChunk)!.ResponseId!;
        }

        async IAsyncEnumerable<ResponseChunk> StreamTurnAsync(
            string? previousId, [EnumeratorCancellation] CancellationToken ct)
        {
            if (previousId == "block")
            {
                try
                {
                    yield return new ResponseChunk { ContentDelta = "working" };
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                }
                finally
                {
                    Interlocked.Increment(ref drainedTurns);
                }
                yield break;
            }

            var id = previousId is null ? $"root-{Interlocked.Increment(ref roots)}" : "child";
            yield return new ResponseChunk { ResponseId = id, CatalogName = "local" };
        }
    }

    [Fact]
    public async Task Responses_cleanup_deletes_tracked_roots_even_if_an_active_turn_does_not_drain()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var responses = Substitute.For<IResponsesService>();
        var conversation = new ResponsesConversation(responses, NullLogger.Instance, TimeSpan.Zero);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.True(conversation.TryTrackRoot("root", "local"));
        var active = conversation.RunTurnAsync(_ => release.Task, cts.Token);
        var queued = conversation.RunTurnAsync(
            _ => throw new InvalidOperationException("The queued turn should not start."), cts.Token);
        try
        {
            await conversation.CleanupAsync().WaitAsync(cts.Token);
            Assert.False(active.IsCompleted);
            Assert.False(await queued.WaitAsync(cts.Token));
            await responses.Received(1).DeleteResponseAsync("root", "local", Arg.Any<CancellationToken>());
            Assert.False(conversation.TryTrackRoot("late", "local"));
        }
        finally
        {
            release.TrySetResult();
            await active.WaitAsync(cts.Token);
        }
    }

    [Fact]
    public async Task Responses_open_delivery_failure_discards_the_owner()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        await using var audio = new AudioService(new FakeAudioBackend());
        var responses = Substitute.For<IResponsesService>();
        await using var chat = SdkHandlerRegistration.RegisterAll(
            dispatcher, Substitute.For<IModelCatalogService>(), Substitute.For<IChatService>(), audio, responses);
        await using var stream = new FailFirstFlushStream();
        using var channel = new IpcResponseChannel(stream);
        await dispatcher.DispatchAsync(new IpcRequest(IpcOps.ResponsesOpen, JsonElementHelpers.EmptyObjectElement),
            channel, cts.Token);

        stream.Position = 0;
        await using var frames = NdjsonFramer.ReadFramesAsync(stream, cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await frames.MoveNextAsync());
        var unsent = Assert.IsType<IpcResponse>(
            JsonSerializer.Deserialize(frames.Current.Span, IpcJsonContext.Default.IpcMessage));
        var ownerId = unsent.Result.GetProperty("owner_id").GetString();
        await using var turn = await OpenPeerAsync(dispatcher, cts.Token);
        await turn.SendRequestAsync(IpcOps.ResponsesComplete, JsonSerializer.SerializeToElement(
            new ResponsesCompleteArgs("vision", []) { OwnerId = ownerId },
            SdkHandlersJsonContext.Default.ResponsesCompleteArgs));
        Assert.Equal(IpcErrorKinds.ResponsesOwnerClosed, Assert.IsType<IpcError>(await turn.ReadAsync()).ErrorKind);
        await responses.DidNotReceive().CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private sealed class FailFirstFlushStream : MemoryStream
    {
        private bool _failed;

        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            if (_failed)
            {
                return base.FlushAsync(cancellationToken);
            }
            _failed = true;
            return Task.FromException(new IOException("Could not deliver the open response."));
        }
    }

    [Fact]
    public async Task Audio_control_disconnect_releases_its_session_but_events_disconnect_does_not()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var backend = new FakeAudioBackend();
        await using var audio = new AudioService(backend);
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ResolveModelIdAsync("whisper", Arg.Any<CancellationToken>()).Returns("whisper-cpu:1");
        await using var chat = SdkHandlerRegistration.RegisterAll(
            dispatcher, catalog, Substitute.For<IChatService>(), audio);

        await using var control = await OpenPeerAsync(dispatcher, cts.Token);
        await using var other = await OpenPeerAsync(dispatcher, cts.Token);
        var sessionId = await OpenLiveAsync(control);
        var otherId = await OpenLiveAsync(other);
        var session = backend.OpenedSessions[0];
        var otherSession = backend.OpenedSessions[1];

        await using (var events = await OpenPeerAsync(dispatcher, cts.Token))
        {
            await events.SendRequestAsync(IpcOps.AudioLiveEvents, JsonSerializer.SerializeToElement(
                new AudioLiveEventsArgs(sessionId), SdkHandlersJsonContext.Default.AudioLiveEventsArgs));
            await session.PushEventAsync(new TranscriptionEvent { Text = "hello" });
            Assert.IsType<IpcStreamEvent>(await events.ReadAsync());
        }
        Assert.NotNull(audio.GetLiveSession(sessionId));
        Assert.Equal(0, session.DisposeCalls);

        await control.DisposeAsync();
        Assert.Null(audio.GetLiveSession(sessionId));
        Assert.Equal(1, session.DisposeCalls);
        Assert.Equal(0, session.StopCalls);
        Assert.NotNull(audio.GetLiveSession(otherId));
        Assert.Equal(0, otherSession.DisposeCalls);

        await other.SendRequestAsync(IpcOps.AudioLiveStop, JsonSerializer.SerializeToElement(
            new AudioLiveStopArgs(otherId), SdkHandlersJsonContext.Default.AudioLiveStopArgs));
        Assert.IsType<IpcResponse>(await other.ReadAsync());
        await other.DisposeAsync();
        Assert.Null(audio.GetLiveSession(otherId));
        Assert.Equal(1, otherSession.StopCalls);
        Assert.Equal(1, otherSession.DisposeCalls);

        static async Task<string> OpenLiveAsync(TestPeer peer)
        {
            await peer.SendRequestAsync(IpcOps.AudioLiveOpen, JsonSerializer.SerializeToElement(
                new AudioLiveOpenArgs("whisper", null), SdkHandlersJsonContext.Default.AudioLiveOpenArgs));
            return Assert.IsType<IpcResponse>(await peer.ReadAsync()).Result.GetProperty("session_id").GetString()!;
        }
    }

    private static async Task<TestPeer> OpenPeerAsync(IpcDispatcher dispatcher, CancellationToken ct)
    {
        var (client, server) = DuplexPipePair.Create();
        var serverTask = new IpcConnectionHandler(server, ownsStream: true, dispatcher, "daemon-test").RunAsync(ct);
        var peer = new TestPeer(client, serverTask, ct);
        try
        {
            await SendAsync(client, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "test"), ct);
            var handshake = Assert.IsType<DaemonHandshakeMessage>(await peer.ReadAsync());
            Assert.Equal(dispatcher.HasHandler(IpcOps.ResponsesOpen), handshake.SupportsResponsesOwnership);
            return peer;
        }
        catch
        {
            await peer.DisposeAsync();
            throw;
        }
    }

    private sealed class TestPeer(Stream stream, Task server, CancellationToken ct) : IAsyncDisposable
    {
        private readonly IAsyncEnumerator<ReadOnlyMemory<byte>> _frames =
            NdjsonFramer.ReadFramesAsync(stream, ct).GetAsyncEnumerator(ct);
        private bool _disposed;

        public Task SendRequestAsync(string op, JsonElement payload) =>
            SendAsync(stream, new IpcRequest(op, payload), ct);

        public async Task<IpcMessage?> ReadAsync()
        {
            Assert.True(await _frames.MoveNextAsync());
            return JsonSerializer.Deserialize(_frames.Current.Span, IpcJsonContext.Default.IpcMessage);
        }

        public async ValueTask DisposeAsync()
        {
            if (_disposed) { return; }
            _disposed = true;
            await _frames.DisposeAsync();
            await stream.DisposeAsync();
            await server.WaitAsync(ct);
        }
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
