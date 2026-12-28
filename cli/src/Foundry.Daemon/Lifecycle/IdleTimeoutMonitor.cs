// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Daemon.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundry.Daemon.Lifecycle;

/// <summary>
/// Idle-timeout monitor. Tracks the most recent activity timestamp;
/// when no activity has been recorded for at least the configured timeout,
/// invokes the supplied shutdown callback (the host wires it to
/// <see cref="DaemonShutdown.RunAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// A <see langword="null"/> or non-positive
/// <c>timeout</c> disables the monitor entirely (<see cref="IsEnabled"/>
/// is <see langword="false"/>); <see cref="Start"/> becomes a no-op.
/// </para>
/// <para>
/// <strong>Composition.</strong> The IPC dispatcher hooks
/// <see cref="RecordIpcActivity"/> via <c>IpcDispatcher.SetActivityCallback</c>
/// — every dispatched request resets the idle timer. Because all CLI-driven
/// model operations (<c>chat.complete</c>, <c>model.load</c>,
/// <c>model.unload</c>, etc.) flow through the IPC dispatcher, IPC activity
/// already covers active-model usage; <see cref="RecordModelActivity"/> exists
/// for callers that drive the SDK without going through IPC (e.g. future
/// in-process daemon tooling). The monitor itself owns no I/O — just a clock,
/// a tick, and a callback.
/// </para>
/// </remarks>
internal sealed class IdleTimeoutMonitor : IAsyncDisposable
{
    private readonly TimeSpan _timeout;
    private readonly IFileSystemClock _clock;
    private readonly Func<CancellationToken, Task> _onTimeout;
    private readonly TimeSpan _pollInterval;
    private readonly ILogger<IdleTimeoutMonitor> _logger;
    private readonly bool _enabled;

    private long _lastActivityTicks;
    private CancellationTokenSource? _cts;
    private Task? _loop;

    public IdleTimeoutMonitor(
        TimeSpan? timeout,
        IFileSystemClock clock,
        Func<CancellationToken, Task> onTimeout,
        TimeSpan? pollInterval = null,
        ILogger<IdleTimeoutMonitor>? logger = null)
    {
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _onTimeout = onTimeout ?? throw new ArgumentNullException(nameof(onTimeout));
        _logger = logger ?? NullLogger<IdleTimeoutMonitor>.Instance;

        _enabled = timeout.HasValue && timeout.Value > TimeSpan.Zero;
        _timeout = _enabled ? timeout!.Value : TimeSpan.Zero;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(15);

        _lastActivityTicks = clock.UtcNow.UtcTicks;
    }

    /// <summary><see langword="false"/> when constructed with a null or non-positive timeout.</summary>
    public bool IsEnabled => _enabled;

    /// <summary>Configured idle timeout (<see cref="TimeSpan.Zero"/> when disabled).</summary>
    public TimeSpan Timeout => _timeout;

    /// <summary>Last recorded activity timestamp (UTC).</summary>
    public DateTimeOffset LastActivity =>
        new(Volatile.Read(ref _lastActivityTicks), TimeSpan.Zero);

    /// <summary>Records an IPC request — call from the dispatcher's request entry path.</summary>
    public void RecordIpcActivity()
    {
        if (!_enabled) return;
        Volatile.Write(ref _lastActivityTicks, _clock.UtcNow.UtcTicks);
    }

    /// <summary>Records a loaded-model interaction — call from chat/completion handlers.</summary>
    public void RecordModelActivity()
    {
        if (!_enabled) return;
        Volatile.Write(ref _lastActivityTicks, _clock.UtcNow.UtcTicks);
    }

    /// <summary>
    /// Starts the background poll loop. No-op when <see cref="IsEnabled"/> is
    /// <see langword="false"/>. Throws <see cref="InvalidOperationException"/>
    /// if started twice.
    /// </summary>
    public void Start(CancellationToken cancellationToken)
    {
        if (!_enabled) return;
        if (_cts is not null) throw new InvalidOperationException("IdleTimeoutMonitor already started.");

        _cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var token = _cts.Token;
        _loop = Task.Run(() => RunLoopAsync(token), CancellationToken.None);
    }

    /// <summary>Stops the background loop. Idempotent.</summary>
    public async Task StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
        var loop = _loop;
        _loop = null;
        if (loop is not null)
        {
            try { await loop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        cts.Dispose();
    }

    /// <summary>
    /// Test-friendly synchronous poll. Returns <see langword="true"/> if the
    /// idle threshold has been crossed (and invokes the shutdown callback);
    /// otherwise <see langword="false"/>. Disabled monitors always return
    /// <see langword="false"/>.
    /// </summary>
    internal async Task<bool> CheckOnceAsync(CancellationToken cancellationToken)
    {
        if (!_enabled) return false;

        var now = _clock.UtcNow.UtcTicks;
        var idleTicks = now - Volatile.Read(ref _lastActivityTicks);
        if (idleTicks < _timeout.Ticks) return false;

        _logger.LogInformation("Idle timeout reached (idle for {Idle}); invoking shutdown", TimeSpan.FromTicks(idleTicks));
        await _onTimeout(cancellationToken).ConfigureAwait(false);
        return true;
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                if (await CheckOnceAsync(cancellationToken).ConfigureAwait(false))
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Idle timeout shutdown callback threw");
                return;
            }
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
