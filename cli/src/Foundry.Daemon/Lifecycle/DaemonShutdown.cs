// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Daemon.Lifecycle.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundry.Daemon.Lifecycle;

/// <summary>
/// Orchestrates the daemon shutdown sequence.
/// <para>Called from <c>DaemonHost</c> on SIGINT/Ctrl+C, on
/// <c>daemon.shutdown</c> IPC op, or by the
/// <see cref="IdleTimeoutMonitor"/>. Idempotent — safe to invoke multiple
/// times; the second call is a no-op once the state machine has reached
/// Stopping (or Failed during the prior attempt).</para>
/// <para>Order:</para>
/// <list type="number">
///   <item>Transition state machine → <see cref="DaemonState.Stopping"/>.</item>
///   <item><see cref="IIpcServerHost.StopAsync"/> — stop accepting new
///         connections and drain in-flight requests with grace period.</item>
///   <item><see cref="IModelLifecycleHost.UnloadAllAsync"/> — evict loaded models.</item>
///   <item><see cref="ISdkBootstrap.StopWebServiceAsync"/> — tear down the SDK web service.</item>
///   <item><see cref="IAsyncDisposable.DisposeAsync"/> — release the process-wide SDK manager and native resources.</item>
///   <item>Flush logs (host-supplied callback).</item>
///   <item><see cref="IDaemonDiscoveryWriter.DeleteAsync"/> — remove <c>~/.foundry/daemon.json</c>.</item>
/// </list>
/// <para>
/// Returns <see cref="DaemonExitCodes.Success"/> for a clean shutdown. If any
/// step throws the failure is logged and the next step still runs (best-effort
/// teardown — we never want to leak a stale daemon.json or bound IPC handle).
/// </para>
/// </summary>
internal sealed class DaemonShutdown
{
    private readonly DaemonStateMachine _state;
    private readonly IIpcServerHost _ipc;
    private readonly IModelLifecycleHost _models;
    private readonly ISdkBootstrap _sdk;
    private readonly IDaemonDiscoveryWriter _discovery;
    private readonly ILogger<DaemonShutdown> _logger;
    private readonly DaemonShutdownOptions _options;

    public DaemonShutdown(
        DaemonStateMachine state,
        IIpcServerHost ipc,
        IModelLifecycleHost models,
        ISdkBootstrap sdk,
        IDaemonDiscoveryWriter discovery,
        ILogger<DaemonShutdown>? logger = null,
        DaemonShutdownOptions? options = null)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _ipc = ipc ?? throw new ArgumentNullException(nameof(ipc));
        _models = models ?? throw new ArgumentNullException(nameof(models));
        _sdk = sdk ?? throw new ArgumentNullException(nameof(sdk));
        _discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
        _logger = logger ?? NullLogger<DaemonShutdown>.Instance;
        _options = options ?? new DaemonShutdownOptions();
    }

    /// <summary>
    /// Runs the shutdown sequence. Returns <see cref="DaemonExitCodes.Success"/>;
    /// individual step failures are swallowed (logged) so cleanup always runs
    /// to completion.
    /// </summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        // Idempotency: a second concurrent call sees state already Stopping
        // (or Failed) and returns Success without re-running cleanup.
        if (_state.Current is DaemonState.Stopping or DaemonState.Failed)
        {
            _logger.LogDebug("Shutdown invoked but state is already {State}; treating as no-op", _state.Current);
            return DaemonExitCodes.Success;
        }

        // Transition to Stopping — legal from Bootstrap, Initializing, Ready.
        // TryTransition handles the unlikely race with another shutdown caller.
        if (!_state.TryTransition(DaemonState.Stopping))
        {
            _logger.LogDebug("Could not transition to Stopping (current={State}); proceeding with cleanup anyway", _state.Current);
        }

        // 1. Stop accepting new IPC connections + drain in-flight with grace.
        await SafeAsync("ipc.stop", () => _ipc.StopAsync(_options.GracePeriod, cancellationToken)).ConfigureAwait(false);

        // 2. Unload all models before stopping the SDK web service.
        await SafeAsync("models.unload", () => _models.UnloadAllAsync(cancellationToken)).ConfigureAwait(false);

        // 3. Stop the SDK's web service. (The original prompt referenced
        //    `IIpcServerHost.StopWebServiceAsync` but the SDK web service per
        // lives behind ISdkBootstrap; documented as a deviation.)
        await SafeAsync("sdk.web-service.stop", () => _sdk.StopWebServiceAsync(cancellationToken)).ConfigureAwait(false);

        // 4. Dispose the process-wide SDK manager while shutdown is still
        // observable. This is the managed boundary for native runtime and GPU
        // teardown; the OS may continue kernel-level process deletion after
        // it returns, so the client independently waits for PID disappearance.
        await SafeAsync("sdk.dispose", async () =>
        {
            // Cancelled unloading may have left session work running. Never
            // dispose its SDK resources until an uncancellable drain succeeds.
            await _models.DrainSessionsAsync(CancellationToken.None).ConfigureAwait(false);
            await _sdk.DisposeAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);

        // 5. Flush logs so anything we wrote during shutdown reaches disk.
        Safe("logs.flush", () => _options.LogFlush?.Invoke());

        // 6. Delete daemon.json so no stale entry lingers for the CLI's
        //    discovery scan. Idempotent in the contract — safe even if Step 7
        //    of startup never wrote the file.
        await SafeAsync("discovery.delete", () => _discovery.DeleteAsync(cancellationToken)).ConfigureAwait(false);

        _logger.LogInformation("Daemon shutdown complete");
        return DaemonExitCodes.Success;
    }

    private async Task SafeAsync(string step, Func<Task> action)
    {
        try
        {
            _logger.LogInformation("Shutdown step: {Step}", step);
            await action().ConfigureAwait(false);
            _logger.LogInformation("Shutdown step completed: {Step}", step);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Shutdown step {Step} threw; continuing teardown", step);
        }
    }

    private void Safe(string step, Action action)
    {
        try
        {
            _logger.LogInformation("Shutdown step: {Step}", step);
            action();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Shutdown step {Step} threw; continuing teardown", step);
        }
    }
}

/// <summary>Configuration for <see cref="DaemonShutdown"/>.</summary>
internal sealed class DaemonShutdownOptions
{
    /// <summary>Grace period passed to <see cref="IIpcServerHost.StopAsync"/>. Default 5s.</summary>
    public TimeSpan GracePeriod { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Optional callback invoked after the SDK manager is disposed, before
    /// daemon.json is deleted. The host wires this to
    /// <see cref="Logging.DaemonFileLoggerProvider.Flush"/>.
    /// </summary>
    public Action? LogFlush { get; init; }
}
