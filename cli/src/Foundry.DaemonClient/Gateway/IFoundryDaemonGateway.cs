// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.DaemonClient.Gateway;

/// <summary>
/// CLI-side connection manager for the per-user <c>foundrylocald</c> daemon
///. Lazy: implementations must be side-effect free at construction
/// — DI resolution alone never spawns the daemon. The daemon is only
/// contacted when a CLI command handler explicitly invokes
/// <see cref="ConnectAsync(CancellationToken)"/> (or an IPC service method that calls it
/// internally).
/// </summary>
public interface IFoundryDaemonGateway
{
    /// <summary>
    /// Returns a connected <see cref="IIpcClient"/> usable in any daemon
    /// state. If the daemon is not running, the gateway acquires the spawn
    /// lock, starts <c>foundrylocald</c> detached with configured defaults, and polls
    /// try-connect until the IPC connect timeout elapses.
    /// </summary>
    /// <exception cref="Foundry.Core.Errors.DaemonProtocolVersionMismatchException">
    /// CLI vs daemon protocol versions do not match. Hard fail.
    /// </exception>
    /// <exception cref="Foundry.Core.Errors.DaemonUnreachableException">
    /// IPC never came up before the connect timeout, or the daemon binary is
    /// missing (corrupt install).
    /// </exception>
    Task<IIpcClient> ConnectAsync(CancellationToken cancellationToken)
        => ConnectAsync(spawnOptions: null, cancellationToken);

    /// <summary>
    /// Same as <see cref="ConnectAsync(CancellationToken)"/>, but forwards the
    /// supplied <paramref name="spawnOptions"/> to the daemon binary when a
    /// fresh spawn happens. A non-null set replaces configured defaults, so
    /// an explicitly disabled idle timeout stays disabled. If a daemon is
    /// already listening (try-connect succeeds before the spawn step),
    /// <paramref name="spawnOptions"/> is ignored and the existing daemon's
    /// configuration is used as-is.
    /// </summary>
    Task<IIpcClient> ConnectAsync(DaemonSpawnOptions? spawnOptions, CancellationToken cancellationToken);

    /// <summary>
    /// Returns a connected <see cref="IIpcClient"/> if a daemon is already
    /// listening, or <see langword="null"/> otherwise. Never spawns. Used by
    /// "passive" CLI ops (<c>server status</c>, <c>server stop</c>) that must
    /// not bring up a daemon as a side effect of asking whether one exists.
    /// </summary>
    /// <exception cref="Foundry.Core.Errors.DaemonProtocolVersionMismatchException">
    /// CLI vs daemon protocol versions do not match — surfaced by the IPC
    /// connector during handshake. Hard fail; the gateway does not catch it.
    /// </exception>
    Task<IIpcClient?> TryConnectAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Connects without spawning using a known older protocol version and
    /// dispatches <c>daemon.shutdown</c>. No other operation is permitted on
    /// the compatibility connection.
    /// </summary>
    Task TryShutdownIncompatibleDaemonAsync(
        int protocolVersion,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException("Incompatible daemon shutdown is not supported by this gateway.");

    /// <summary>
    /// Required before any SDK-backed op (catalog.*, model.*, chat.*) per
    ///. Issues <c>daemon.status</c>; if not Ready, subscribes to
    /// <c>daemon.startup.subscribe</c> and relays EP-progress / heartbeat
    /// events to <paramref name="startupEventSink"/>. Returns when the daemon
    /// transitions to Ready; throws on Failed transition or startup
    /// inactivity timeout.
    /// </summary>
    /// <exception cref="Foundry.Core.Errors.DaemonStartupFailedException">
    /// Daemon recorded a Failed transition; the recorded diagnostic is
    /// surfaced via the exception message.
    /// </exception>
    /// <exception cref="Foundry.Core.Errors.DaemonUnreachableException">
    /// No heartbeat or progress event arrived within the startup-inactivity
    /// timeout window.
    /// </exception>
    Task EnsureReadyAsync(
        IIpcClient client,
        IProgress<DaemonStartupEvent>? startupEventSink,
        CancellationToken cancellationToken);
}
