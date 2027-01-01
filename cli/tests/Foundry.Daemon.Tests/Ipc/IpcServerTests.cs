// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Foundry.Core.Daemon;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Ipc;
using Foundry.Daemon.Sdk;
using Foundry.Daemon.Tests.Sdk;
using Microsoft.Win32.SafeHandles;
using NSubstitute;

namespace Foundry.Daemon.Tests.Ipc;

[Trait("Category", "Unit")]
[Collection(nameof(IpcServerTestCollection))]
public class IpcServerTests
{
    private sealed class StubStateProvider : IDaemonStateProvider
    {
        public DaemonState CurrentState { get; set; } = DaemonState.Ready;
        public string? StartupFailureDiagnostic { get; set; }
    }

    /// <summary>
    /// Connects a duplex stream to <paramref name="address"/> using whichever
    /// transport the OS dictates.
    /// </summary>
    private static async Task<Stream> ConnectClientAsync(DaemonAddress address, CancellationToken cancellationToken)
    {
        if (address.Kind == DaemonAddress.AddressKind.WindowsNamedPipe)
        {
            var pipe = new NamedPipeClientStream(".", address.Value, PipeDirection.InOut,
                PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await pipe.ConnectAsync(cancellationToken);
            return pipe;
        }
        else
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(address.Value), cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
    }

    private static async Task SendAsync(Stream s, IpcMessage msg, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(msg, IpcJsonContext.Default.IpcMessage);
        await NdjsonFramer.WriteFrameAsync(s, bytes, ct);
        await s.FlushAsync(ct);
    }

    [Fact]
    public async Task Server_accepts_connection_and_completes_handshake()
    {
        var address = CreateIsolatedAddress();

        var dispatcher = new IpcDispatcher(new StubStateProvider());
        dispatcher.RegisterHandler(IpcOpRegistry.DaemonStatus, async (req, ch, ct) =>
            await ch.SendResponseAsync(req.CorrelationId, req.OpId, JsonDocument.Parse("{}").RootElement, ct));

        await using var server = new IpcServer(address, dispatcher, "daemon-1.0");
        await server.StartAsync();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var client = await ConnectClientAsync(address, cts.Token);

            // Send client handshake.
            await SendAsync(client, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "test-cli-1.0"), cts.Token);

            // Receive server handshake.
            await using var frames = NdjsonFramer.ReadFramesAsync(client, cts.Token).GetAsyncEnumerator(cts.Token);
            Assert.True(await frames.MoveNextAsync());
            var msg = JsonSerializer.Deserialize(frames.Current.Span, IpcJsonContext.Default.IpcMessage);
            var serverHs = Assert.IsType<DaemonHandshakeMessage>(msg);
            Assert.Equal(HandshakeRoles.Server, serverHs.Role);
            Assert.Equal(ProtocolVersion.Current, serverHs.ProtocolVersion);
            Assert.Equal("daemon-1.0", serverHs.AppVersion);
        }
        finally
        {
            await server.StopAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Responses_owner_limit_leaves_capacity_for_turns_and_status()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var address = CreateIsolatedAddress();
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        var responses = Substitute.For<IResponsesService>();
        var session = Substitute.For<IResponsesSession>();
        responses.CreateSessionAsync("vision", Arg.Any<CancellationToken>()).Returns(session);
        session.StreamResponseAsync(Arg.Any<IReadOnlyList<ResponseInputTurn>>(), null, null, Arg.Any<CancellationToken>())
            .Returns(_ => CompleteTurnAsync());
        await using var audio = new AudioService(new FakeAudioBackend());
        await using var chat = SdkHandlerRegistration.RegisterAll(
            dispatcher, Substitute.For<IModelCatalogService>(), Substitute.For<IChatService>(), audio, responses);
        dispatcher.RegisterHandler(IpcOps.DaemonStatus, (req, channel, ct) =>
            channel.SendResponseAsync(req.CorrelationId, req.OpId, JsonElementHelpers.EmptyObjectElement, ct));
        await using var server = new IpcServer(address, dispatcher, "daemon-test", maxConcurrency: 2);
        await server.StartAsync(cts.Token);

        await using var owner = await OpenConnectionAsync();
        var opened = Assert.IsType<IpcResponse>(await SendRequestAsync(owner, IpcOps.ResponsesOpen));
        var ownerId = opened.Result.GetProperty("owner_id").GetString()!;
        await using var work = await OpenConnectionAsync();
        var rejected = Assert.IsType<IpcError>(await SendRequestAsync(work, IpcOps.ResponsesOpen));
        Assert.Equal(IpcErrorKinds.ResponsesOwnerLimit, rejected.ErrorKind);

        var turn = Assert.IsType<IpcResponse>(await SendRequestAsync(work, IpcOps.ResponsesComplete,
            JsonSerializer.SerializeToElement(new ResponsesCompleteArgs("vision", []) { OwnerId = ownerId },
                SdkHandlersJsonContext.Default.ResponsesCompleteArgs)));
        Assert.Equal("root", JsonSerializer.Deserialize(turn.Result, SdkHandlersJsonContext.Default.ResponseChunk)!.ResponseId);
        Assert.IsType<IpcResponse>(await SendRequestAsync(work, IpcOps.DaemonStatus));

        Assert.IsType<IpcResponse>(await SendRequestAsync(owner, IpcOps.ResponsesClose,
            JsonSerializer.SerializeToElement(new ResponsesCloseArgs(ownerId), SdkHandlersJsonContext.Default.ResponsesCloseArgs)));
        rejected = Assert.IsType<IpcError>(await SendRequestAsync(work, IpcOps.ResponsesOpen));
        Assert.Equal(IpcErrorKinds.ResponsesOwnerLimit, rejected.ErrorKind);
        await owner.DisposeAsync();

        // The socket close is observed asynchronously by the server.
        IpcMessage? nextOwner;
        while ((nextOwner = await SendRequestAsync(work, IpcOps.ResponsesOpen)) is IpcError error)
        {
            Assert.Equal(IpcErrorKinds.ResponsesOwnerLimit, error.ErrorKind);
            await Task.Delay(TimeSpan.FromMilliseconds(10), cts.Token);
        }
        Assert.IsType<IpcResponse>(nextOwner);

        async Task<Stream> OpenConnectionAsync()
        {
            var stream = await ConnectClientAsync(address, cts.Token);
            try
            {
                await SendAsync(stream, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "test"),
                    cts.Token);
                Assert.True(Assert.IsType<DaemonHandshakeMessage>(await ReadFrameAsync(stream)).SupportsResponsesOwnership);
                return stream;
            }
            catch
            {
                await stream.DisposeAsync();
                throw;
            }
        }

        async Task<IpcMessage?> SendRequestAsync(Stream stream, string op, JsonElement? args = null)
        {
            await SendAsync(stream, new IpcRequest(op, args ?? JsonElementHelpers.EmptyObjectElement), cts.Token);
            return await ReadFrameAsync(stream);
        }

        async Task<IpcMessage?> ReadFrameAsync(Stream stream)
        {
            await using var frames = NdjsonFramer.ReadFramesAsync(stream, cts.Token).GetAsyncEnumerator(cts.Token);
            Assert.True(await frames.MoveNextAsync());
            return JsonSerializer.Deserialize(frames.Current.Span, IpcJsonContext.Default.IpcMessage);
        }

        static async IAsyncEnumerable<ResponseChunk> CompleteTurnAsync()
        {
            yield return new ResponseChunk { ResponseId = "root" };
            await Task.CompletedTask;
        }
    }

    [Fact]
    public async Task WindowsServer_GrantsPipeAccessOnlyToCurrentUser()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var address = CreateIsolatedAddress();
        await using var server = new IpcServer(address, new IpcDispatcher(new StubStateProvider()), "daemon-1.0");
        await server.StartAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pipe = new NamedPipeClientStream(".", address.Value, PipeDirection.InOut, PipeOptions.Asynchronous);
        await pipe.ConnectAsync(cts.Token);

        using var identity = WindowsIdentity.GetCurrent();
        var security = pipe.GetAccessControl();
        Assert.Equal(identity.User, security.GetOwner(typeof(SecurityIdentifier)));
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
        var rule = Assert.Single(rules.OfType<PipeAccessRule>());
        Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
        Assert.Equal(identity.User, rule.IdentityReference);
    }

    [Fact]
    public async Task WindowsServer_RequiresExclusiveInitialPipe()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var address = CreateIsolatedAddress();
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        await using var server = new IpcServer(address, dispatcher, "daemon-1.0");
        await using (var existing = new NamedPipeServerStream(address.Value, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
        {
            await Assert.ThrowsAsync<Foundry.Daemon.Lifecycle.Contracts.DaemonBindContentionException>(
                () => server.StartAsync());
        }

        await using var replacement = new IpcServer(address, dispatcher, "daemon-1.0");
        await replacement.StartAsync();
    }

    [Fact]
    public async Task WindowsServer_RejectsAnonymousHandshake()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var address = CreateIsolatedAddress();
        await using var server = new IpcServer(address, new IpcDispatcher(new StubStateProvider()), "daemon-1.0");
        await server.StartAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = new NamedPipeClientStream(".", address.Value, PipeDirection.InOut,
            PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        await client.ConnectAsync(cts.Token);
        await SendAsync(client, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "test"), cts.Token);

        await using var frames = NdjsonFramer.ReadFramesAsync(client, cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.False(await frames.MoveNextAsync());
    }

    [Fact]
    public async Task WindowsServer_RejectsHandshakeAndRequestsWhenPeerSidDoesNotMatch()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var address = CreateIsolatedAddress();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var listener = new NamedPipeServerStream(address.Value, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var accept = listener.WaitForConnectionAsync(cts.Token);
        await using var client = await ConnectClientAsync(address, cts.Token);
        await accept;

        using var identity = WindowsIdentity.GetCurrent();
        var currentUser = identity.User!;
        var otherUser = new SecurityIdentifier(
            identity.IsSystem ? WellKnownSidType.LocalServiceSid : WellKnownSidType.LocalSystemSid, null);
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        var dispatchCount = 0;
        dispatcher.RegisterHandler(IpcOps.DaemonStatus, (_, _, _) =>
        {
            Interlocked.Increment(ref dispatchCount);
            return Task.CompletedTask;
        });
        var peerWasIdentified = false;
        var handler = new IpcConnectionHandler(listener, ownsStream: true, dispatcher, "daemon-1.0",
            authenticatePeer: () =>
            {
                if (!OperatingSystem.IsWindows())
                {
                    return false;
                }

                peerWasIdentified = IpcServer.IsWindowsPeer(listener, currentUser);
                return IpcServer.IsWindowsPeer(listener, otherUser);
            });

        using var framesToSend = new MemoryStream();
        await SendAsync(framesToSend, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "test"),
            cts.Token);
        await SendAsync(framesToSend, new IpcRequest(IpcOps.DaemonStatus, JsonSerializer.SerializeToElement(new { }))
        {
            CorrelationId = "status",
        }, cts.Token);
        var connection = handler.RunAsync(cts.Token);
        try
        {
            await client.WriteAsync(framesToSend.ToArray(), cts.Token);

            await using var frames = NdjsonFramer.ReadFramesAsync(client, cts.Token).GetAsyncEnumerator(cts.Token);
            Assert.False(await frames.MoveNextAsync());
            await connection.WaitAsync(cts.Token);
            Assert.True(peerWasIdentified);
            Assert.Equal(0, dispatchCount);
        }
        finally
        {
            await cts.CancelAsync();
            await connection.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WindowsServer_KeepsPreviousListenerOpenUntilReplacementExists(bool acceptFails)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var address = CreateIsolatedAddress();
        await using var server = new IpcServer(address, new IpcDispatcher(new StubStateProvider()), "daemon-1.0");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        SafePipeHandle? firstHandle = null;
        var firstReplacement = new TaskCompletionSource<(SafePipeHandle Previous, SafePipeHandle Next, bool PreviousWasOpen)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        await server.StartAsync(
            waitForWindowsConnection: (pipe, token) =>
            {
                if (firstHandle is null)
                {
                    firstHandle = pipe.SafePipeHandle;
                    if (acceptFails)
                    {
                        return Task.FromException(new IOException("Test accept failure."));
                    }
                }

                return pipe.WaitForConnectionAsync(token);
            },
            onWindowsReplacementCreated: pipe =>
            {
                firstReplacement.TrySetResult((firstHandle!, pipe.SafePipeHandle, !firstHandle!.IsClosed));
            });

        async Task CompleteHandshakeAsync()
        {
            await using var client = await ConnectClientAsync(address, cts.Token);
            await SendAsync(client, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "test"),
                cts.Token);
            await using var frames = NdjsonFramer.ReadFramesAsync(client, cts.Token).GetAsyncEnumerator(cts.Token);
            Assert.True(await frames.MoveNextAsync());
            var response = JsonSerializer.Deserialize(frames.Current.Span, IpcJsonContext.Default.IpcMessage);
            Assert.Equal(HandshakeRoles.Server, Assert.IsType<DaemonHandshakeMessage>(response).Role);
        }

        async Task WaitForCloseAsync(SafePipeHandle handle)
        {
            while (!handle.IsClosed)
            {
                await Task.Delay(10, cts.Token);
            }
        }

        try
        {
            if (!acceptFails)
            {
                await CompleteHandshakeAsync();
            }

            var (previousHandle, replacementHandle, previousWasOpen) = await firstReplacement.Task.WaitAsync(cts.Token);
            Assert.True(previousWasOpen);
            await WaitForCloseAsync(previousHandle);
            await CompleteHandshakeAsync();
            await WaitForCloseAsync(replacementHandle);
        }
        finally
        {
            await server.StopAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task WindowsServer_ImmediateStopReleasesPipe()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var address = CreateIsolatedAddress();
        await using var server = new IpcServer(address, new IpcDispatcher(new StubStateProvider()), "daemon-1.0");
        await server.StartAsync();
        await server.StopAsync(TimeSpan.FromSeconds(5));

        await using var freshPipe = new NamedPipeServerStream(address.Value, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance);
    }

    [Fact]
    public async Task WindowsServer_HoldsUserOnlyGlobalSingletonForPipe()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var address = CreateIsolatedAddress();
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        await using var server = new IpcServer(address, dispatcher, "daemon-test");
        await server.StartAsync();

        var mutexName = IpcServer.BuildWindowsSingletonMutexName(address.Value);
        using var mutex = Mutex.OpenExisting($@"Global\{mutexName}",
            new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });

        var samePipe = DaemonAddress.FromEndpoint(address.Kind, address.Value.ToUpperInvariant());
        await using var duplicate = new IpcServer(samePipe, dispatcher, "daemon-test");
        await Assert.ThrowsAsync<Foundry.Daemon.Lifecycle.Contracts.DaemonBindContentionException>(
            () => duplicate.StartAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Server_reclaims_slot_after_incomplete_handshake(bool sendPartialFrame)
    {
        var address = CreateIsolatedAddress();
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        await using var server = new IpcServer(address, dispatcher, "daemon-test", maxConcurrency: 1)
        {
            HandshakeTimeout = TimeSpan.FromMilliseconds(500),
        };
        await server.StartAsync();

        using var watchdog = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var incomplete = await ConnectClientAsync(address, watchdog.Token);
        if (sendPartialFrame)
        {
            await incomplete.WriteAsync("{"u8.ToArray(), watchdog.Token);
        }

        Assert.Equal(0, await incomplete.ReadAsync(new byte[1], watchdog.Token));
        await using var healthy = await ConnectClientAsync(address, watchdog.Token);
        await SendAsync(healthy, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "client-test"),
            watchdog.Token);
        await using var frames = NdjsonFramer.ReadFramesAsync(healthy, watchdog.Token).GetAsyncEnumerator();
        Assert.True(await frames.MoveNextAsync());
        var reply = Assert.IsType<DaemonHandshakeMessage>(
            JsonSerializer.Deserialize(frames.Current.Span, IpcJsonContext.Default.IpcMessage));
        Assert.Equal(HandshakeRoles.Server, reply.Role);
    }

    [Fact]
    public async Task Server_StartAsync_throws_when_called_twice()
    {
        var address = CreateIsolatedAddress();
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        await using var server = new IpcServer(address, dispatcher, "daemon-1.0");
        await server.StartAsync();
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(async () => await server.StartAsync());
        }
        finally
        {
            await server.StopAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task Server_StopAsync_drains_active_connections()
    {
        var address = CreateIsolatedAddress();
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        dispatcher.RegisterHandler(IpcOpRegistry.DaemonStatus, async (req, ch, ct) =>
            await ch.SendResponseAsync(req.CorrelationId, req.OpId, JsonDocument.Parse("{}").RootElement, ct));

        await using var server = new IpcServer(address, dispatcher, "daemon-1.0");
        await server.StartAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var client = await ConnectClientAsync(address, cts.Token);
        await SendAsync(client, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "c"), cts.Token);

        // Read server handshake to confirm the connection is live.
        await using var frames = NdjsonFramer.ReadFramesAsync(client, cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await frames.MoveNextAsync());

        // Stop the server — should complete within the drain timeout.
        await server.StopAsync(TimeSpan.FromSeconds(5), cts.Token);
    }

    [Fact]
    public async Task Server_accepts_second_connection_while_first_is_active()
    {
        var address = CreateIsolatedAddress();
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        dispatcher.RegisterHandler(IpcOpRegistry.DaemonStatus, async (req, ch, ct) =>
            await ch.SendResponseAsync(req.CorrelationId, req.OpId, JsonDocument.Parse("{}").RootElement, ct));

        await using var server = new IpcServer(address, dispatcher, "daemon-1.0");
        await server.StartAsync();

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var first = await ConnectClientAsync(address, cts.Token);
            await SendAsync(first, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "first"), cts.Token);
            await using var firstFrames = NdjsonFramer.ReadFramesAsync(first, cts.Token).GetAsyncEnumerator(cts.Token);
            Assert.True(await firstFrames.MoveNextAsync());

            await using var second = await ConnectClientAsync(address, cts.Token);
            await SendAsync(second, new DaemonHandshakeMessage(HandshakeRoles.Client, ProtocolVersion.Current, "second"), cts.Token);
            await using var secondFrames = NdjsonFramer.ReadFramesAsync(second, cts.Token).GetAsyncEnumerator(cts.Token);
            Assert.True(await secondFrames.MoveNextAsync());
            var msg = JsonSerializer.Deserialize(secondFrames.Current.Span, IpcJsonContext.Default.IpcMessage);
            Assert.IsType<DaemonHandshakeMessage>(msg);
        }
        finally
        {
            await server.StopAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public Task Server_constructor_validates_max_concurrency()
    {
        var address = CreateIsolatedAddress();
        var dispatcher = new IpcDispatcher(new StubStateProvider());

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new IpcServer(address, dispatcher, "daemon-1.0", maxConcurrency: 0));
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Second_StartAsync_against_same_address_preserves_first_listener()
    {
        var address = CreateIsolatedAddress();
        var dispatcher = new IpcDispatcher(new StubStateProvider());

        await using var first = new IpcServer(address, dispatcher, "daemon-1.0");
        await first.StartAsync();
        try
        {
            await using var second = new IpcServer(address, dispatcher, "daemon-1.0");
            await Assert.ThrowsAsync<Foundry.Daemon.Lifecycle.Contracts.DaemonBindContentionException>(
                async () => await second.StartAsync());
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var client = await ConnectClientAsync(address, cts.Token);
        }
        finally
        {
            await first.StopAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task StopAsync_retains_singleton_until_server_is_disposed()
    {
        var address = CreateIsolatedAddress();
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        var first = new IpcServer(address, dispatcher, "daemon-1.0");
        await first.StartAsync();
        await first.StopAsync(TimeSpan.FromSeconds(5));

        await using (var second = new IpcServer(address, dispatcher, "daemon-1.0"))
        {
            await Assert.ThrowsAsync<Foundry.Daemon.Lifecycle.Contracts.DaemonBindContentionException>(
                async () => await second.StartAsync());
        }

        await first.DisposeAsync();
        await using var third = new IpcServer(address, dispatcher, "daemon-1.0");
        await third.StartAsync();
    }

    private static DaemonAddress CreateIsolatedAddress()
    {
        if (OperatingSystem.IsWindows())
        {
            return DaemonAddress.FromEndpoint(
                DaemonAddress.AddressKind.WindowsNamedPipe,
                $"foundry-cli-test-{Guid.NewGuid():N}");
        }

        var path = Path.Combine(Path.GetTempPath(), $"foundry-cli-test-{Guid.NewGuid():N}.sock");
        return DaemonAddress.FromEndpoint(DaemonAddress.AddressKind.UnixDomainSocket, path);
    }
}

/// <summary>
/// Tests that bind the per-user IPC address must not run in parallel —
/// they share the singleton address and would collide.
/// </summary>
[CollectionDefinition(nameof(IpcServerTestCollection), DisableParallelization = true)]
public sealed class IpcServerTestCollection { }
