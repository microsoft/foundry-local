// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Config;
using Foundry.Core.Daemon;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Gateway;
using Foundry.DaemonClient.Process;
using Foundry.DaemonClient.Progress;

namespace Foundry.DaemonClient.Sdk;

/// <summary>
/// CLI-side <see cref="IServerService"/>. <c>server status</c> / <c>server
/// stop</c> intentionally use <see cref="IFoundryDaemonGateway.TryConnectAsync"/>
/// (no-spawn) so they remain side-effect free even when no daemon is running.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="StartAsync"/> is "ensure the daemon is up": it spawns
/// (via <see cref="IFoundryDaemonGateway.ConnectAsync(DaemonSpawnOptions?, CancellationToken)"/>)
/// when needed, waits for Ready, then queries <c>daemon.web-urls</c> to surface
/// the SDK's OpenAI-compatible endpoint URLs.
/// </para>
/// <para>
/// <see cref="GetStatusAsync"/> issues <c>daemon.status</c> only — it does
/// NOT invoke EnsureReadyAsync, and it never spawns a daemon. A
/// Bootstrap/Initializing/Failed daemon is reported with its actual
/// <see cref="ServerStatus.State"/> rather than blocking. (This is
/// intentional — <c>foundry server status</c> should give a quick answer,
/// not wait for EP downloads or pop a daemon process into existence.)
/// </para>
/// <para>
/// <see cref="StopAsync"/> issues <c>daemon.shutdown</c> directly via the
/// no-spawn connect path — the canonical lifecycle op per
/// <c>IpcOpRegistry</c>. The daemon's state-gated dispatcher accepts
/// shutdown in any state except Failed, which auto-exits. When discovery is
/// available, the command waits for that exact daemon process to disappear
/// before reporting success.
/// </para>
/// </remarks>
internal sealed class IpcServerService : IServerService
{
    private readonly IFoundryDaemonGateway _gateway;
    private readonly IDaemonStartupProgressReporter _startupProgress;
    private readonly IConfigResolver? _config;
    private readonly DaemonGatewayOptions _options;
    private readonly TimeProvider _time;
    private readonly Func<CancellationToken, Task<bool>> _discoveryFileExists;
    private readonly IDaemonProcessMonitor? _processMonitor;

    public IpcServerService(
        IFoundryDaemonGateway gateway,
        IDaemonStartupProgressReporter? startupProgress = null,
        IConfigResolver? config = null,
        DaemonGatewayOptions? options = null,
        TimeProvider? timeProvider = null,
        Func<CancellationToken, Task<bool>>? discoveryFileExists = null,
        IDaemonProcessMonitor? processMonitor = null)
    {
        ArgumentNullException.ThrowIfNull(gateway);
        _gateway = gateway;
        _startupProgress = startupProgress ?? new NullDaemonStartupProgressReporter();
        _config = config;
        _options = options ?? new DaemonGatewayOptions();
        _time = timeProvider ?? TimeProvider.System;
        _discoveryFileExists = discoveryFileExists ?? (async ct =>
            await DaemonDiscoveryFile.TryReadAsync(ct).ConfigureAwait(false) is not null);
        _processMonitor = processMonitor;
    }

    public async Task<ServerStatus> StartAsync(DaemonSpawnOptions? spawnOptions = null, CancellationToken cancellationToken = default)
    {
        // Spawn-aware connect: if no daemon is listening, render the
        // "Starting Foundry Local server" banner before kicking off the
        // spawn so the user understands the upcoming pause. The reporter's
        // hooks are no-ops in JSON mode (NullDaemonStartupProgressReporter),
        // so they're safe to call unconditionally.
        var spawned = false;
        var client = await _gateway.TryConnectAsync(cancellationToken).ConfigureAwait(false);
        if (client is null)
        {
            _startupProgress.OnSpawnStarted();
            client = await _gateway.ConnectAsync(
                spawnOptions ?? DaemonReadyConnector.BuildSpawnOptions(_config),
                cancellationToken).ConfigureAwait(false);
            spawned = true;
        }

        await using (client.ConfigureAwait(false))
        {
            await _startupProgress.TrackAsync(
                sink => _gateway.EnsureReadyAsync(client, sink, cancellationToken),
                cancellationToken).ConfigureAwait(false);

            var urls = await client.RequestAsync(
                IpcOps.DaemonWebUrls,
                new EmptyArgs(),
                IpcDtosJsonContext.Default.EmptyArgs,
                IpcDtosJsonContext.Default.DaemonWebUrlsResponse,
                cancellationToken).ConfigureAwait(false);

            // Close the spawn affordance with "Server ready (URL)". Skipped
            // when no spawn happened — keeps the silent fast path quiet.
            if (spawned)
            {
                _startupProgress.OnSpawnReady(urls.WebUrls);
            }

            return new ServerStatus
            {
                State = DaemonState.Ready,
                Running = true,
                Urls = urls.WebUrls,
            };
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        var daemon = _processMonitor is null
            ? null
            : await _processMonitor.CaptureAsync(cancellationToken).ConfigureAwait(false);

        // No-spawn: if no daemon is listening there is nothing to stop. This
        // is the central guarantee `server stop` makes — invoking it must
        // never bring a daemon into existence.
        IIpcClient? client;
        try
        {
            client = await _gateway.TryConnectAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (DaemonProtocolVersionMismatchException ex)
            when (ex.ActualVersion is 1 or 2)
        {
            try
            {
                await _gateway
                    .TryShutdownIncompatibleDaemonAsync(ex.ActualVersion, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (DaemonStartupFailedException)
            {
                // Failed daemon will exit on its own; nothing to stop.
            }
            catch (DaemonShuttingDownException)
            {
                // Shutdown already in progress — treat as success.
            }
            if (_processMonitor is not null)
            {
                await WaitUntilStoppedAsync(daemon, cancellationToken).ConfigureAwait(false);
            }
            return;
        }
        if (client is null)
        {
            if (daemon is not null && _processMonitor is not null)
            {
                // No daemon received shutdown. Wait for any captured process,
                // but a crashed daemon's stale discovery cannot delete itself.
                await WaitUntilProcessDisappearsAsync(daemon, cancellationToken).ConfigureAwait(false);
            }
            else if (_processMonitor is not null)
            {
                await WaitUntilStoppedAsync(daemon, cancellationToken).ConfigureAwait(false);
            }
            return;
        }

        await using (client.ConfigureAwait(false))
        {
            // daemon.shutdown is dispatcher-allowed in every non-Failed state;
            // intentionally skip EnsureReadyAsync. If the daemon is in Failed
            // (rejected by the dispatcher) or already Stopping, there is
            // nothing left for `server stop` to do — surface idempotent
            // success rather than propagating the lifecycle exception.
            try
            {
                await client.RequestAsync(
                    IpcOps.DaemonShutdown,
                    new EmptyArgs(),
                    IpcDtosJsonContext.Default.EmptyArgs,
                    IpcDtosJsonContext.Default.EmptyArgs,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (DaemonStartupFailedException)
            {
                // Failed daemon will exit on its own; nothing to stop.
            }
            catch (DaemonShuttingDownException)
            {
                // Shutdown already in progress — treat as success.
            }
            catch (DaemonUnreachableException)
            {
                // Daemon dropped the connection mid-shutdown. The shutdown
                // request was accepted (or the process is already gone), so
                // surface success.
            }
        }

        if (_processMonitor is not null)
        {
            await WaitUntilStoppedAsync(daemon, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task<ServerStatus> RestartAsync(DaemonSpawnOptions? spawnOptions = null, CancellationToken cancellationToken = default)
    {
        await StopAsync(cancellationToken).ConfigureAwait(false);
        if (_processMonitor is null)
        {
            await WaitUntilStoppedAsync(daemon: null, cancellationToken).ConfigureAwait(false);
        }
        return await StartAsync(spawnOptions, cancellationToken).ConfigureAwait(false);
    }

    private async Task WaitUntilStoppedAsync(
        DaemonDiscoveryInfo? daemon,
        CancellationToken cancellationToken)
    {
        if (daemon is not null && _processMonitor is not null)
        {
            await WaitUntilProcessDisappearsAsync(daemon, cancellationToken).ConfigureAwait(false);
        }

        // Discovery may still identify a dead predecessor while a replacement
        // accepts IPC. PID disappearance alone cannot identify our connection.
        // The daemon's shutdown sequence (see Foundry.Daemon.Lifecycle.DaemonShutdown):
        //   1. ipc.stop                 — IPC pipe closes first
        //   2. models.unload
        //   3. sdk.web-service.stop     — web port released here
        //   4. sdk.dispose              — native/GPU resources released here
        //   5. logs.flush
        //   6. discovery.delete         — daemon.json deleted last
        // IPC-unreachable alone is therefore too eager: the new daemon spawn
        // could race the old one's web-port release. We additionally require
        // the discovery file to be gone, matching `server status`'s
        // "fully gone" criterion (TryConnect null AND no discovery file).
        var deadline = _time.GetUtcNow() + _options.IpcConnectTimeout;
        var interval = _options.InitialConnectPollInterval;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var ipcReachable = true;
            try
            {
                var client = await _gateway.TryConnectAsync(cancellationToken).ConfigureAwait(false);
                ipcReachable = client is not null;
                if (client is not null)
                {
                    await client.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (DaemonProtocolVersionMismatchException ex)
                when (ex.ActualVersion is 1 or 2)
            {
            }

            if (!ipcReachable)
            {
                var discoveryPresent = await _discoveryFileExists(cancellationToken).ConfigureAwait(false);
                if (!discoveryPresent)
                {
                    return;
                }
            }

            if (_time.GetUtcNow() >= deadline)
            {
                throw new DaemonUnreachableException(
                    $"Daemon did not finish stopping within {_options.IpcConnectTimeout.TotalSeconds:F0}s. Check 'foundry server status' and 'foundry server logs' to see what it's doing.");
            }

            await Task.Delay(interval, _time, cancellationToken).ConfigureAwait(false);
            var nextTicks = Math.Min(interval.Ticks * 2, _options.MaxConnectPollInterval.Ticks);
            interval = TimeSpan.FromTicks(nextTicks);
        }
    }

    private async Task WaitUntilProcessDisappearsAsync(
        DaemonDiscoveryInfo daemon,
        CancellationToken cancellationToken)
    {
        var deadline = _time.GetUtcNow() + _options.DaemonShutdownTimeout;
        var interval = _options.InitialConnectPollInterval;

        while (_processMonitor!.IsPresent(daemon))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_time.GetUtcNow() >= deadline)
            {
                throw new DaemonUnreachableException(
                    $"Daemon process {daemon.ProcessId} remains present after {_options.DaemonShutdownTimeout.TotalSeconds:F0}s; Foundry Local resources may still be bound. Check 'foundry server logs' and the operating system process/GPU diagnostics before starting another server.");
            }

            await Task.Delay(interval, _time, cancellationToken).ConfigureAwait(false);
            var nextTicks = Math.Min(interval.Ticks * 2, _options.MaxConnectPollInterval.Ticks);
            interval = TimeSpan.FromTicks(nextTicks);
        }
    }

    public async Task<ServerStatus> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        // No-spawn: asking for status must never spawn a daemon.
        var client = await _gateway.TryConnectAsync(cancellationToken).ConfigureAwait(false);
        if (client is null)
        {
            return new ServerStatus { State = null, Running = false, Urls = Array.Empty<string>() };
        }

        await using (client.ConfigureAwait(false))
        {
            // Skip EnsureReadyAsync — status answers must be fast
            // even during Bootstrap/Initializing.
            var status = await client.RequestAsync(
                IpcOps.DaemonStatus,
                new EmptyArgs(),
                IpcDtosJsonContext.Default.EmptyArgs,
                IpcDtosJsonContext.Default.DaemonStatusResponse,
                cancellationToken).ConfigureAwait(false);

            if (status.State != DaemonState.Ready)
            {
                return new ServerStatus
                {
                    State = status.State,
                    Running = false,
                    Urls = Array.Empty<string>(),
                    Diagnostic = status.Diagnostic,
                };
            }

            var urls = await client.RequestAsync(
                IpcOps.DaemonWebUrls,
                new EmptyArgs(),
                IpcDtosJsonContext.Default.EmptyArgs,
                IpcDtosJsonContext.Default.DaemonWebUrlsResponse,
                cancellationToken).ConfigureAwait(false);

            return new ServerStatus
            {
                State = DaemonState.Ready,
                Running = true,
                Urls = urls.WebUrls,
            };
        }
    }
}
