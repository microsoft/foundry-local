// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

/// <summary>
/// Lifecycle abstraction for the daemon IPC server.
/// </summary>

namespace Foundry.Daemon.Lifecycle.Contracts;

/// <summary>
/// Per-user IPC server abstraction consumed by <c>DaemonStartup</c> /
/// <c>DaemonShutdown</c>. The production implementation binds a
/// <c>NamedPipeServerStream</c> on Windows or a UDS <c>Socket</c> elsewhere.
/// </summary>
internal interface IIpcServerHost
{
    /// <summary>
    /// Binds the per-user pipe / UDS path. Throws
    /// <see cref="DaemonBindContentionException"/> when another daemon already
    /// owns the address (bind is the singleton guard).
    /// </summary>
    Task BindAsync(CancellationToken ct);

    /// <summary>
    /// Runs the accept loop (one task per connection). Returns when the loop
    /// is cancelled or the underlying listener is disposed.
    /// </summary>
    Task RunAcceptLoopAsync(CancellationToken ct);

    /// <summary>
    /// Stops accepting new connections, signals in-flight handlers to cancel,
    /// and waits up to <paramref name="grace"/> for them to drain.
    /// Idempotent.
    /// </summary>
    Task StopAsync(TimeSpan grace, CancellationToken ct);
}
