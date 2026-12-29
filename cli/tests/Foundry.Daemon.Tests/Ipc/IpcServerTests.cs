// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Foundry.Core.Daemon;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Errors;
using Foundry.Daemon.Ipc;
using Foundry.Daemon.Lifecycle.Contracts;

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
            var pipe = new NamedPipeClientStream(".", address.Value, PipeDirection.InOut, PipeOptions.Asynchronous);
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
        await Assert.ThrowsAsync<DaemonBindContentionException>(() => duplicate.StartAsync());
    }

    [Fact]
    public async Task WindowsServer_RejectsPipeAlreadyBoundWithoutGlobalSingleton()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var address = CreateIsolatedAddress();
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        using var identity = WindowsIdentity.GetCurrent();
        var user = Assert.IsType<SecurityIdentifier>(identity.User);
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        await using (var legacyPipe = NamedPipeServerStreamAcl.Create(address.Value, PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
            inBufferSize: 0, outBufferSize: 0, pipeSecurity: security))
        {
            await using var server = new IpcServer(address, dispatcher, "daemon-test");
            await Assert.ThrowsAsync<DaemonBindContentionException>(() => server.StartAsync());
        }

        await using var replacement = new IpcServer(address, dispatcher, "daemon-test");
        await replacement.StartAsync();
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
