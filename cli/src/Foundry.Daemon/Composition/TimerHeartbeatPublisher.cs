// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Daemon.Lifecycle.Contracts;

namespace Foundry.Daemon.Composition;

/// <summary>
/// Publishes daemon-startup heartbeat events at a fixed cadence while the
/// daemon is initializing.
/// </summary>
internal sealed class TimerHeartbeatPublisher : IHeartbeatPublisher, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly IProgress<DaemonStartupEvent>? _events;
    private readonly Func<DaemonState>? _stateProvider;
    private System.Timers.Timer? _timer;

    public TimerHeartbeatPublisher()
    {
    }

    public TimerHeartbeatPublisher(
        IProgress<DaemonStartupEvent> events,
        Func<DaemonState> stateProvider)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(stateProvider);
        _events = events;
        _stateProvider = stateProvider;
    }

    /// <summary>UTC timestamp of the most recent tick. Default value is <c>UtcNow</c> at construction.</summary>
    public DateTimeOffset LastTickUtc { get; private set; } = DateTimeOffset.UtcNow;

    /// <summary>Total number of ticks observed (lifetime of this publisher instance).</summary>
    public long TickCount { get; private set; }

    public void Start(TimeSpan cadence)
    {
        if (cadence <= TimeSpan.Zero)
        {
            return;
        }
        lock (_gate)
        {
            if (_timer is not null)
            {
                return; // idempotent
            }
            _timer = new System.Timers.Timer(cadence.TotalMilliseconds)
            {
                AutoReset = true,
            };
            _timer.Elapsed += OnTick;
            _timer.Start();
        }
    }

    public Task StopAsync()
    {
        System.Timers.Timer? timer;
        lock (_gate)
        {
            timer = _timer;
            _timer = null;
        }
        timer?.Stop();
        timer?.Dispose();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        var t = StopAsync();
        return new ValueTask(t);
    }

    private void OnTick(object? sender, System.Timers.ElapsedEventArgs e)
    {
        LastTickUtc = e.SignalTime.ToUniversalTime();
        TickCount++;
        _events?.Report(new DaemonStartupEvent
        {
            Kind = "heartbeat",
            State = _stateProvider?.Invoke() ?? DaemonState.Initializing,
            Message = "Daemon startup is still in progress.",
        });
    }
}
