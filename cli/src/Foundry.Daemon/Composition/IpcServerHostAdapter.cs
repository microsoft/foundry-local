// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Daemon.Ipc;
using Foundry.Daemon.Lifecycle.Contracts;

namespace Foundry.Daemon.Composition;

/// <summary>
/// Adapts the production <see cref="IpcServer"/> to the
/// <see cref="IIpcServerHost"/> contract <c>DaemonStartup</c> /
/// <c>DaemonShutdown</c> consume. <see cref="BindAsync"/> delegates to
/// <see cref="IpcServer.StartAsync"/> (which performs the synchronous
/// bind plus the accept-loop kickoff), and <see cref="StopAsync"/>
/// forwards verbatim. Bind contention surfaces as the original
/// <see cref="DaemonBindContentionException"/> from the synchronous bind
/// path so <c>DaemonStartup</c>'s "AlreadyRunning" early-exit fires
/// correctly.
/// </summary>
internal sealed class IpcServerHostAdapter : IIpcServerHost, IAsyncDisposable
{
    private readonly IpcServer _server;

    public IpcServerHostAdapter(IpcServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        _server = server;
    }

    public Task BindAsync(CancellationToken ct) => _server.StartAsync(ct);

    /// <summary>
    /// Returns a task that completes when the server's accept loop has been
    /// asked to stop. <see cref="IpcServer"/> owns the loop lifecycle
    /// internally — the lifecycle host doesn't need to await individual
    /// connections, so this hands back a sentinel that resolves only when
    /// the server is stopping.
    /// </summary>
    public Task RunAcceptLoopAsync(CancellationToken ct)
        => Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, ct);

    public Task StopAsync(TimeSpan grace, CancellationToken ct)
        => _server.StopAsync(grace, ct);

    public ValueTask DisposeAsync() => _server.DisposeAsync();
}
