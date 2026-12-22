// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon;
using Foundry.Core.Daemon.Ipc;

namespace Foundry.DaemonClient.Gateway;

/// <summary>
/// Establishes a connected <see cref="IIpcClient"/> against a
/// <see cref="DaemonAddress"/>, performing the protocol-version handshake.
/// Returns <c>null</c> when the daemon is not currently listening (caller
/// then decides whether to spawn). Throws
/// <see cref="Foundry.Core.Errors.DaemonProtocolVersionMismatchException"/>
/// when the daemon is reachable but the wire protocol disagrees.
/// </summary>
/// <remarks>
/// This is the boundary between the gateway (which knows what to do
/// with a connect failure) and the transport (which knows how to
/// open a pipe / socket). Production code provides the
/// implementation that wraps <c>NamedPipeClientStream</c> / UDS
/// <c>Socket</c>; tests substitute a scripted double.
/// </remarks>
public interface IIpcClientConnector
{
    Task<IIpcClient?> TryConnectAsync(DaemonAddress address, CancellationToken cancellationToken);

    Task<IIpcClient?> TryConnectAsync(
        DaemonAddress address,
        int protocolVersion,
        CancellationToken cancellationToken)
    {
        if (protocolVersion != ProtocolVersion.Current)
        {
            throw new NotSupportedException("Connecting with an older protocol version is not supported by this connector.");
        }

        return TryConnectAsync(address, cancellationToken);
    }
}
