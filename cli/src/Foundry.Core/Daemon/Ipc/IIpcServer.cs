// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Daemon.Ipc;

/// <summary>
/// Daemon-side IPC server. Binds the per-user IPC address
/// (<see cref="DaemonAddress.ForCurrentUser"/>) and hands each accepted
/// connection to an <see cref="IpcDispatcher"/>-driven handler.
/// </summary>
/// <remarks>
/// <para>
/// Lifecycle: <see cref="StartAsync"/> binds and launches the accept loop;
/// <see cref="StopAsync"/> stops accepting and drains in-flight handler
/// tasks within the supplied timeout. Both methods are idempotent.
/// </para>
/// <para>
/// Concurrency: implementations cap concurrent handlers at
/// <see cref="MaxConcurrency"/> (default 16); requests beyond the cap wait
/// for a slot via internal back-pressure.
/// </para>
/// </remarks>
public interface IIpcServer : IAsyncDisposable
{
    /// <summary>The address this server is bound to (set after <see cref="StartAsync"/>).</summary>
    DaemonAddress Address { get; }

    /// <summary>Maximum number of in-flight per-connection handlers.</summary>
    int MaxConcurrency { get; }

    /// <summary>
    /// Binds the IPC address and launches the accept loop. Throws if the
    /// address is already bound (per the daemon-singleton guard);
    /// callers should treat that as the dedicated "already running" exit
    /// path.
    /// </summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Stops accepting new connections, signals in-flight handlers to wind
    /// down, and waits for them up to the supplied timeout
    /// graceful drain).
    /// </summary>
    Task StopAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
}
