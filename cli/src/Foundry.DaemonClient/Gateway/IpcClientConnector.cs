// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.IO.Pipes;
using System.Net.Sockets;
using System.Security.Principal;
using Foundry.Core.Daemon;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Errors;
using Foundry.Core.Services;
using Foundry.DaemonClient.Ipc;

namespace Foundry.DaemonClient.Gateway;

/// <summary>
/// Production <see cref="IIpcClientConnector"/>: opens the per-user named
/// pipe (Windows) or Unix domain socket, performs the handshake via
/// <see cref="IpcClient.WrapStream"/>, and returns a connected
/// <see cref="IIpcClient"/>. Returns <see langword="null"/> when the daemon
/// is not yet listening so the gateway can drive the spawn / poll loop.
/// </summary>
/// <remarks>
/// <para>
/// The default <see cref="ConnectTimeout"/> is intentionally short
/// (250 ms): TryConnect is on the hot path of every CLI invocation, and a
/// healthy local daemon should answer in tens of ms. A timeout here means
/// "no daemon yet" — the gateway translates that into spawn-or-wait.
/// </para>
/// <para>
/// Protocol-version mismatch surfaces synchronously as
/// <see cref="DaemonProtocolVersionMismatchException"/> from
/// <see cref="IpcClient.WrapStream"/>; this connector lets it propagate so
/// the gateway can hard-fail without spawning over the top of an
/// incompatible daemon.
/// </para>
/// </remarks>
internal sealed class IpcClientConnector : IIpcClientConnector
{
    /// <summary>Per-attempt connect timeout. Kept small to keep the hot path responsive.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>App version stamped into the handshake; surfaced server-side for log/diagnostic use.</summary>
    public string ClientAppVersion { get; init; } = ResolveDefaultClientAppVersion();

    public async Task<IIpcClient?> TryConnectAsync(DaemonAddress address, CancellationToken cancellationToken)
        => await TryConnectAsync(address, ProtocolVersion.Current, cancellationToken).ConfigureAwait(false);

    public async Task<IIpcClient?> TryConnectAsync(
        DaemonAddress address,
        int protocolVersion,
        CancellationToken cancellationToken)
    {
        // Step 1: open the transport. Failures here are interpreted as
        // "daemon not listening" and surfaced as null so the gateway drives
        // the spawn flow. Any other exception (notably handshake failures)
        // is propagated.
        Stream? stream;
        try
        {
            stream = await OpenTransportAsync(address, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException)
        {
            return null;
        }
        catch (IOException)
        {
            // Pipe not found / broken — daemon not listening yet.
            return null;
        }
        catch (SocketException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            // Different user owns the address, or NTFS DACL blocks us.
            // Treat as "not our daemon" — the gateway will surface a clearer
            // error after the spawn attempt fails.
            return null;
        }

        if (stream is null)
        {
            return null;
        }

        // Step 2: handshake. Errors during handshake are NOT recoverable by
        // spawning over the daemon — let them surface so the gateway can
        // make the correct decision. Always dispose the underlying stream
        // on failure.
        try
        {
            return await IpcClient.WrapStream(
                stream,
                ClientAppVersion,
                protocolVersion,
                ownsStream: true,
                cancellationToken)
                .ConfigureAwait(false);
        }
        catch (DaemonProtocolVersionMismatchException)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        catch (DaemonUnreachableException)
        {
            // Daemon closed mid-handshake — treat as "not listening" so the
            // gateway can re-poll / spawn. WrapStream already disposed the
            // stream as part of its own catch block.
            return null;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<Stream?> OpenTransportAsync(DaemonAddress address, CancellationToken cancellationToken)
    {
        switch (address.Kind)
        {
            case DaemonAddress.AddressKind.WindowsNamedPipe when OperatingSystem.IsWindows():
            {
                var pipe = new NamedPipeClientStream(
                    serverName: ".",
                    pipeName: address.Value,
                    direction: PipeDirection.InOut,
                    options: PipeOptions.Asynchronous,
                    impersonationLevel: TokenImpersonationLevel.Identification);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(ConnectTimeout);
                    await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
                    using var identity = WindowsIdentity.GetCurrent();
                    if (identity.User is not { } user ||
                        pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)) is not SecurityIdentifier owner ||
                        !user.Equals(owner))
                    {
                        throw new UnauthorizedAccessException("The daemon pipe is not owned by the current Windows user.");
                    }
                    return pipe;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    pipe.Dispose();
                    return null; // connect timed out — treat as "not listening"
                }
                catch
                {
                    pipe.Dispose();
                    throw;
                }
            }

            case DaemonAddress.AddressKind.UnixDomainSocket:
            {
                var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    timeout.CancelAfter(ConnectTimeout);
                    await socket.ConnectAsync(new UnixDomainSocketEndPoint(address.Value), timeout.Token)
                        .ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    socket.Dispose();
                    return null;
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused
                                              || ex.SocketErrorCode == SocketError.AddressNotAvailable)
                {
                    socket.Dispose();
                    return null;
                }
                catch (FileNotFoundException)
                {
                    socket.Dispose();
                    return null;
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            }

            default:
                throw new InvalidOperationException(
                    $"Unsupported daemon address kind '{address.Kind}'.");
        }
    }

    private static string ResolveDefaultClientAppVersion()
        => new VersionService(typeof(IpcClientConnector).Assembly).GetVersion();
}
