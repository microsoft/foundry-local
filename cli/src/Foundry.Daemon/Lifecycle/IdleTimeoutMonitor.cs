// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Daemon.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundry.Daemon.Lifecycle;

/// <summary>
/// Idle-timeout monitor. When no IPC request has been in flight for the configured timeout,
/// invokes the supplied shutdown callback (the host wires it to
/// <see cref="DaemonShutdown.RunAsync"/>).
/// </summary>
/// <remarks>
/// <para>
/// A <see langword="null"/> or non-positive
/// <c>timeout</c> disables the monitor entirely (<see cref="IsEnabled"/>
/// is <see langword="false"/>); <see cref="Start"/> becomes a no-op.
/// </para>
/// Requests sent directly to the SDK HTTP service do not go through this monitor.
/// </remarks>
internal sealed class IdleTimeoutMonitor : IAsyncDisposable
{
    private readonly TimeSpan _timeout;
    private readonly IFileSystemClock _clock;
    private readonly Func<CancellationToken, Task> _onTimeout;
    private readonly TimeSpan _pollInterval;
    private readonly ILogger<IdleTimeoutMonitor> _logger;
    private readonly bool _enabled;

    private readonly object _gate = new();
    private DateTimeOffset _idleSince;
    private int _activeIpcRequests;
    private bool _shutdownCommitted;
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

        _idleSince = clock.UtcNow;
    }

    /// <summary><see langword="false"/> when constructed with a null or non-positive timeout.</summary>
    public bool IsEnabled => _enabled;

    /// <summary>Configured idle timeout (<see cref="TimeSpan.Zero"/> when disabled).</summary>
    public TimeSpan Timeout => _timeout;

    internal bool TryBeginIpcRequest()
    {
        lock (_gate)
        {
            if (_shutdownCommitted) return false;
            _activeIpcRequests++;
            return true;
        }
    }

    internal void EndIpcRequest()
    {
        lock (_gate)
        {
            if (--_activeIpcRequests == 0)
            {
                _idleSince = _clock.UtcNow;
            }
        }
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

        lock (_gate)
        {
            _idleSince = _clock.UtcNow;
        }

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

        TimeSpan idle;
        lock (_gate)
        {
            if (_shutdownCommitted || _activeIpcRequests != 0) return false;
            idle = _clock.UtcNow - _idleSince;
            if (idle < _timeout) return false;

            // Serialize the shutdown decision with IPC admission, not with the callback.
            _shutdownCommitted = true;
        }

        await _onTimeout(cancellationToken).ConfigureAwait(false);
        TryLog(() => _logger.LogInformation("Idle timeout reached (no IPC requests for {Idle}); shutdown requested", idle));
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
                TryLog(() => _logger.LogWarning(ex, "Idle timeout shutdown callback threw"));
                return;
            }
        }
    }

    private static void TryLog(Action log)
    {
        try
        {
            log();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A failed log write must not fault the idle monitor during teardown.
        }
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
