// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Foundry.Core.Daemon;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Errors;
using Foundry.DaemonClient.Gateway;

namespace Foundry.DaemonClient.Tests.Gateway;

/// <summary>
/// Behavioural coverage for the production <see cref="IpcClientConnector"/>
/// — exercises the per-OS transport against a real local pipe / UDS so
/// connect, handshake, and "not listening" semantics are validated in
/// concert.
/// </summary>
[Trait("Category", "Unit")]
[Collection(nameof(IpcClientConnectorCollection))]
public class IpcClientConnectorTests
{
    [Fact]
    public async Task TryConnectAsync_NoListener_ReturnsNull()
    {
        var connector = new IpcClientConnector { ConnectTimeout = TimeSpan.FromMilliseconds(150) };
        // ForCurrentUser would point at an address some other foundrylocald might
        // already own — derive a unique synthetic address instead.
        var address = SyntheticAddress();

        var result = await connector.TryConnectAsync(address, CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task TryConnectAsync_Windows_RejectsPipeOwnedByTokenOwnerGroupBeforeHandshake()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var identity = WindowsIdentity.GetCurrent();
        if (identity.User is not { } user || identity.Owner is not { } owner || owner.Equals(user))
        {
            return; // Requires an elevated token whose default owner is a group.
        }

        var address = SyntheticAddress();
        using var server = CreateWindowsTestPipe(address.Value, owner);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var accepted = server.WaitForConnectionAsync(deadline.Token);
        var connector = new IpcClientConnector { ConnectTimeout = TimeSpan.FromSeconds(2) };
        await using var client = await connector.TryConnectAsync(address, deadline.Token);

        Assert.Null(client);
        await accepted;
        var buffer = new byte[1];
        Assert.Equal(0, await server.ReadAsync(buffer, deadline.Token));
    }

    [Fact]
    public async Task TryConnectAsync_HappyPath_CompletesHandshake()
    {
        var address = SyntheticAddress();
        var connector = new IpcClientConnector { ConnectTimeout = TimeSpan.FromSeconds(2) };

        using var serverReady = new ManualResetEventSlim();
        using var serverDone = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = Task.Run(async () =>
        {
            using var stream = await AcceptOneAsync(address, serverReady, serverDone.Token);
            await using var enumerator = NdjsonFramer.ReadFramesAsync(stream, serverDone.Token).GetAsyncEnumerator();
            // Read client handshake.
            await enumerator.MoveNextAsync();
            // Reply with matching protocol version so handshake succeeds.
            var reply = new DaemonHandshakeMessage(HandshakeRoles.Server, ProtocolVersion.Current, "daemon-test-1.0");
            var bytes = JsonSerializer.SerializeToUtf8Bytes<IpcMessage>(reply, IpcJsonContext.Default.IpcMessage);
            await NdjsonFramer.WriteFrameAsync(stream, bytes, serverDone.Token);
            await stream.FlushAsync(serverDone.Token);
            // Wait briefly so the client's WrapStream finishes reading our handshake before we close.
            await Task.Delay(100, serverDone.Token);
        });

        serverReady.Wait(TimeSpan.FromSeconds(2));

        IIpcClient? client = null;
        try
        {
            client = await connector.TryConnectAsync(address, CancellationToken.None);
            Assert.NotNull(client);
        }
        finally
        {
            if (client is not null)
            {
                await client.DisposeAsync();
            }
            try { await serverTask; } catch { /* shutdown noise */ }
        }
    }

    [Fact]
    public async Task TryConnectAsync_ExplicitProtocol_CompletesHandshakeWithThatVersion()
    {
        const int protocolVersion = 1;
        var address = SyntheticAddress();
        var connector = new IpcClientConnector { ConnectTimeout = TimeSpan.FromSeconds(2) };

        using var serverReady = new ManualResetEventSlim();
        using var serverDone = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = Task.Run(async () =>
        {
            using var stream = await AcceptOneAsync(address, serverReady, serverDone.Token);
            await using var enumerator = NdjsonFramer.ReadFramesAsync(stream, serverDone.Token).GetAsyncEnumerator();
            Assert.True(await enumerator.MoveNextAsync());
            var message = JsonSerializer.Deserialize(
                enumerator.Current.Span,
                IpcJsonContext.Default.IpcMessage);
            var request = Assert.IsType<DaemonHandshakeMessage>(message);
            var reply = new DaemonHandshakeMessage(HandshakeRoles.Server, protocolVersion, "daemon-test-1.0");
            var bytes = JsonSerializer.SerializeToUtf8Bytes<IpcMessage>(reply, IpcJsonContext.Default.IpcMessage);
            await NdjsonFramer.WriteFrameAsync(stream, bytes, serverDone.Token);
            await stream.FlushAsync(serverDone.Token);
            await Task.Delay(100, serverDone.Token);
            return request.ProtocolVersion;
        });

        serverReady.Wait(TimeSpan.FromSeconds(2));

        IIpcClient? client = null;
        try
        {
            client = await connector.TryConnectAsync(address, protocolVersion, CancellationToken.None);
            var receivedProtocolVersion = await serverTask;
            Assert.NotNull(client);
            Assert.Equal(protocolVersion, receivedProtocolVersion);
        }
        finally
        {
            if (client is not null)
            {
                await client.DisposeAsync();
            }
            try { await serverTask; } catch { /* shutdown noise */ }
        }
    }

    [Fact]
    public async Task TryConnectAsync_ProtocolMismatch_Throws_DaemonProtocolVersionMismatch()
    {
        var address = SyntheticAddress();
        var connector = new IpcClientConnector { ConnectTimeout = TimeSpan.FromSeconds(2) };

        using var serverReady = new ManualResetEventSlim();
        using var serverDone = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var serverTask = Task.Run(async () =>
        {
            using var stream = await AcceptOneAsync(address, serverReady, serverDone.Token);
            await using var enumerator = NdjsonFramer.ReadFramesAsync(stream, serverDone.Token).GetAsyncEnumerator();
            await enumerator.MoveNextAsync();
            var reply = new DaemonHandshakeMessage(HandshakeRoles.Server, ProtocolVersion.Current + 1, "daemon-test-1.0");
            var bytes = JsonSerializer.SerializeToUtf8Bytes<IpcMessage>(reply, IpcJsonContext.Default.IpcMessage);
            await NdjsonFramer.WriteFrameAsync(stream, bytes, serverDone.Token);
            await stream.FlushAsync(serverDone.Token);
            await Task.Delay(100, serverDone.Token);
        });

        serverReady.Wait(TimeSpan.FromSeconds(2));

        try
        {
            await Assert.ThrowsAsync<DaemonProtocolVersionMismatchException>(async () =>
                await connector.TryConnectAsync(address, CancellationToken.None));
        }
        finally
        {
            try { await serverTask; } catch { /* shutdown noise */ }
        }
    }

    private static DaemonAddress SyntheticAddress()
    {
        // Use the production factory but post-process the value via reflection to
        // a unique suffix so parallel test runs don't collide on the per-user
        // address. We only need a *valid* address shape; the daemon doesn't have
        // to live there.
        var basis = DaemonAddress.ForCurrentUser();
        if (basis.Kind == DaemonAddress.AddressKind.WindowsNamedPipe)
        {
            // Build via the public BuildWindowsPipeName helper for safety.
            var pipe = DaemonAddress.BuildWindowsPipeName($"S-1-5-{Guid.NewGuid():N}");
            return MakeAddress(DaemonAddress.AddressKind.WindowsNamedPipe, pipe);
        }
        else
        {
            var dir = Path.GetTempPath();
            var path = Path.Combine(dir, $"foundry-test-{Guid.NewGuid():N}.sock");
            return MakeAddress(DaemonAddress.AddressKind.UnixDomainSocket, path);
        }
    }

    private static DaemonAddress MakeAddress(DaemonAddress.AddressKind kind, string value)
    {
        // DaemonAddress's private constructor is invoked via the typed factories.
        // For tests we synthesize via the BuildWindowsPipeName + a public Build helper
        // for sockets; if neither is available we fall back to ForCurrentUser. Use
        // reflection sparingly to construct the readonly struct.
        var ctor = typeof(DaemonAddress).GetConstructors(
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .First(c => c.GetParameters().Length == 2);
        return (DaemonAddress)ctor.Invoke(new object[] { kind, value });
    }

    private static async Task<Stream> AcceptOneAsync(DaemonAddress address, ManualResetEventSlim ready, CancellationToken ct)
    {
        if (OperatingSystem.IsWindows() && address.Kind == DaemonAddress.AddressKind.WindowsNamedPipe)
        {
            var server = CreateWindowsTestPipe(address.Value);
            ready.Set();
            await server.WaitForConnectionAsync(ct);
            return server;
        }
        else
        {
            var dir = Path.GetDirectoryName(address.Value);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            if (File.Exists(address.Value)) File.Delete(address.Value);

            var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(address.Value));
            listener.Listen(1);
            ready.Set();
            try
            {
                var client = await listener.AcceptAsync(ct);
                return new NetworkStream(client, ownsSocket: true);
            }
            finally
            {
                listener.Dispose();
                try { File.Delete(address.Value); } catch { /* best-effort */ }
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static NamedPipeServerStream CreateWindowsTestPipe(string name, SecurityIdentifier? owner = null)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        var security = new PipeSecurity();
        security.SetOwner(owner ?? user);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous, 0, 0, security);
    }
}

[CollectionDefinition(nameof(IpcClientConnectorCollection), DisableParallelization = true)]
public sealed class IpcClientConnectorCollection { }
