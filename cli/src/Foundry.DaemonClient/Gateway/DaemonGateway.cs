// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Config;
using Foundry.Core.Daemon;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Process;
using Foundry.DaemonClient.Sdk;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundry.DaemonClient.Gateway;

/// <summary>
/// Default <see cref="IFoundryDaemonGateway"/>. Implements the contract:
/// <see cref="ConnectAsync"/> walks the lock+spawn flow; <see cref="EnsureReadyAsync"/>
/// queries lifecycle state and (when not yet Ready) subscribes to startup
/// events with an inactivity-bounded loop.
/// </summary>
/// <remarks>
/// <para>
/// The class is constructed entirely from injected abstractions
/// (<see cref="IDaemonAddressProvider"/>, <see cref="IIpcClientConnector"/>,
/// <see cref="IDaemonSpawnLock"/>, <see cref="DaemonProcessLauncher"/>) so
/// every flow is exercisable in unit tests without touching real pipes,
/// real lock files, or real processes. DI resolution must remain
/// side-effect free — the gateway must not do any I/O until
/// <see cref="ConnectAsync"/> is called.
/// </para>
/// <para>
/// On version mismatch (<see cref="DaemonProtocolVersionMismatchException"/>),
/// the gateway does not attempt to respawn — that's a hard fail with a
/// clear next step (<c>foundry server stop</c>).
/// </para>
/// </remarks>
internal sealed class DaemonGateway : IFoundryDaemonGateway
{
    private readonly IDaemonAddressProvider _addressProvider;
    private readonly IIpcClientConnector _connector;
    private readonly IDaemonSpawnLock _spawnLock;
    private readonly DaemonProcessLauncher _launcher;
    private readonly DaemonGatewayOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger<DaemonGateway> _logger;
    private readonly IConfigResolver? _config;

    public DaemonGateway(
        IDaemonAddressProvider addressProvider,
        IIpcClientConnector connector,
        IDaemonSpawnLock spawnLock,
        DaemonProcessLauncher launcher,
        DaemonGatewayOptions? options = null,
        TimeProvider? timeProvider = null,
        ILogger<DaemonGateway>? logger = null,
        IConfigResolver? config = null)
    {
        ArgumentNullException.ThrowIfNull(addressProvider);
        ArgumentNullException.ThrowIfNull(connector);
        ArgumentNullException.ThrowIfNull(spawnLock);
        ArgumentNullException.ThrowIfNull(launcher);
        _addressProvider = addressProvider;
        _connector = connector;
        _spawnLock = spawnLock;
        _launcher = launcher;
        _options = options ?? new DaemonGatewayOptions();
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger<DaemonGateway>.Instance;
        _config = config;
    }

    public Task<IIpcClient> ConnectAsync(CancellationToken cancellationToken)
        => ConnectAsync(spawnOptions: null, cancellationToken);

    public Task<IIpcClient?> TryConnectAsync(CancellationToken cancellationToken)
        => _connector.TryConnectAsync(_addressProvider.GetAddress(), cancellationToken);

    public async Task TryShutdownIncompatibleDaemonAsync(
        int protocolVersion,
        CancellationToken cancellationToken)
    {
        var client = await _connector.TryConnectAsync(
            _addressProvider.GetAddress(),
            protocolVersion,
            cancellationToken).ConfigureAwait(false);
        if (client is null)
        {
            throw new DaemonUnreachableException(
                $"Could not reconnect to the protocol {protocolVersion} daemon to stop it.",
                "Retry 'foundry server stop'. If the daemon remains running, terminate the foundrylocald process and retry your command.");
        }

        await using (client.ConfigureAwait(false))
        {
            try
            {
                await client.RequestAsync(
                    IpcOps.DaemonShutdown,
                    new EmptyArgs(),
                    IpcDtosJsonContext.Default.EmptyArgs,
                    IpcDtosJsonContext.Default.EmptyArgs,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (DaemonUnreachableException)
            {
                // The legacy daemon may close IPC immediately after accepting shutdown.
            }
        }
    }

    public async Task<IIpcClient> ConnectAsync(DaemonSpawnOptions? spawnOptions, CancellationToken cancellationToken)
    {
        var address = _addressProvider.GetAddress();

        // Step 1: cheap try-connect. Healthy-daemon hot path costs one round-trip.
        // Note: when the daemon is already running we deliberately ignore
        // spawnOptions — the existing process already chose its configuration;
        // honouring fresh args would require a restart that the
        // gateway is not authorised to perform.
        var existing = await _connector.TryConnectAsync(address, cancellationToken).ConfigureAwait(false);
        if (existing is not null)
        {
            return existing;
        }

        // Step 2 / 3: acquire the spawn lock — serialises concurrent
        // CLI processes so only one of them spawns the daemon.
        var lockHandle = await _spawnLock
            .TryAcquireAsync(_options.SpawnLockTimeout, cancellationToken)
            .ConfigureAwait(false);
        if (lockHandle is null)
        {
            throw new DaemonUnreachableException(
                $"Could not acquire daemon spawn lock within {_options.SpawnLockTimeout.TotalSeconds:F0}s. Another foundry process may be stuck — try 'foundry server stop' to clear it.");
        }

        try
        {
            // Step 4: re-try connect inside the lock. Someone else may have
            // raced us to spawn while we were waiting on the lock.
            existing = await _connector.TryConnectAsync(address, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                return existing;
            }

            // Step 5: spawn detached.
            spawnOptions ??= ResolveConfiguredSpawnOptions();
            try
            {
                var spawnArgs = spawnOptions?.BuildArguments() ?? Array.Empty<string>();
                _launcher.Spawn(arguments: spawnArgs, ct: cancellationToken);
            }
            catch (DaemonUnreachableException)
            {
                // Already shaped for end-user display — re-throw as-is.
                throw;
            }
            catch (Exception ex)
            {
                throw new DaemonUnreachableException(
                    $"Failed to launch foundrylocald: {ex.Message}");
            }

            // Step 6: poll try-connect with bounded back-off.
            return await PollUntilConnectedAsync(address, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            // Step 7 (always): release the lock so the next CLI doesn't spin.
            lockHandle.Dispose();
        }
    }

    private DaemonSpawnOptions? ResolveConfiguredSpawnOptions() =>
        _config is null
            ? null
            : new DaemonSpawnOptions(
                Port: _config.ResolveServerPortOverride(),
                IdleTimeout: _config.ResolveIdleTimeout(),
                CacheDirectory: _config.ResolveCacheDirectory(),
                LogLevel: _config.ResolveLogLevel());

    public async Task EnsureReadyAsync(
        IIpcClient client,
        IProgress<DaemonStartupEvent>? startupEventSink,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);

        // Step 1: cheap status probe. fast-path: a healthy Ready daemon
        // costs exactly one round-trip.
        var status = await client.RequestAsync(
            IpcOps.DaemonStatus,
            new EmptyArgs(),
            IpcDtosJsonContext.Default.EmptyArgs,
            IpcDtosJsonContext.Default.DaemonStatusResponse,
            cancellationToken).ConfigureAwait(false);

        switch (status.State)
        {
            case DaemonState.Ready:
                return;
            case DaemonState.Failed:
                throw new DaemonStartupFailedException(
                    status.Diagnostic ?? "Daemon failed to start (no diagnostic recorded).");
            case DaemonState.Stopping:
                throw new DaemonShuttingDownException(
                    "Daemon is shutting down. Wait for it to exit, then retry.");
        }

        // Step 2 / 3 / 4: subscribe and pump events.
        await PumpStartupEventsAsync(client, startupEventSink, cancellationToken).ConfigureAwait(false);
    }

    private async Task PumpStartupEventsAsync(
        IIpcClient client,
        IProgress<DaemonStartupEvent>? sink,
        CancellationToken cancellationToken)
    {
        var inactivityCts = new CancellationTokenSource(_options.StartupInactivityTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, inactivityCts.Token);

        var stream = client.RequestStreamAsync(
            IpcOps.DaemonStartupSubscribe,
            new DaemonStartupSubscribeArgs(),
            IpcDtosJsonContext.Default.DaemonStartupSubscribeArgs,
            linked.Token);

        var sawReadyEvent = false;
        try
        {
            await foreach (var frame in stream.ConfigureAwait(false))
            {
                // Any frame counts as activity for the inactivity timer —
                // heartbeats AND progress events both reset it.
                inactivityCts.CancelAfter(_options.StartupInactivityTimeout);

                switch (frame)
                {
                    case IpcStreamEvent evt:
                        var payload = JsonSerializer.Deserialize(
                            evt.Payload,
                            IpcDtosJsonContext.Default.DaemonStartupEvent);
                        if (payload is null)
                        {
                            break;
                        }
                        sink?.Report(payload);
                        if (payload.State == DaemonState.Ready)
                        {
                            sawReadyEvent = true;
                            break;
                        }
                        if (payload.State == DaemonState.Failed)
                        {
                            throw new DaemonStartupFailedException(
                                payload.Diagnostic ?? "Daemon failed to start (no diagnostic recorded).");
                        }
                        break;

                    case IpcResponse finalStatus:
                        var finalPayload = JsonSerializer.Deserialize(
                            finalStatus.Result,
                            IpcDtosJsonContext.Default.DaemonStatusResponse);
                        if (finalPayload?.State == DaemonState.Ready)
                        {
                            return;
                        }
                        if (finalPayload?.State == DaemonState.Failed)
                        {
                            throw new DaemonStartupFailedException(
                                finalPayload.Diagnostic ?? "Daemon failed to start (no diagnostic recorded).");
                        }
                        if (sawReadyEvent)
                        {
                            return;
                        }
                        break;

                    case IpcError error:
                        throw new DaemonStartupFailedException(
                            $"Daemon startup error ({error.ErrorKind}): {error.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (inactivityCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new DaemonUnreachableException(
                $"Daemon startup produced no progress for {_options.StartupInactivityTimeout.TotalSeconds:F0}s. Try 'foundry server logs' to see what it's doing, or 'foundry server stop' to recover.");
        }

        if (sawReadyEvent)
        {
            return;
        }

        // Stream exited without a Ready or Failed signal — treat as inactivity.
        throw new DaemonUnreachableException(
            "Daemon startup stream closed before reaching a terminal state.");
    }

    private async Task<IIpcClient> PollUntilConnectedAsync(
        DaemonAddress address,
        CancellationToken cancellationToken)
    {
        var deadline = _time.GetUtcNow() + _options.IpcConnectTimeout;
        var interval = _options.InitialConnectPollInterval;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var client = await _connector.TryConnectAsync(address, cancellationToken).ConfigureAwait(false);
            if (client is not null)
            {
                _logger.LogDebug("Connected to daemon after spawn at {Address}.", address.Value);
                return client;
            }

            if (_time.GetUtcNow() >= deadline)
            {
                throw new DaemonUnreachableException(
                    $"Daemon did not start listening within {_options.IpcConnectTimeout.TotalSeconds:F0}s. Check 'foundry server logs' for startup errors.");
            }

            try
            {
                await Task.Delay(interval, _time, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            // Exponential back-off, capped.
            var nextTicks = Math.Min(interval.Ticks * 2, _options.MaxConnectPollInterval.Ticks);
            interval = TimeSpan.FromTicks(nextTicks);
        }
    }
}
