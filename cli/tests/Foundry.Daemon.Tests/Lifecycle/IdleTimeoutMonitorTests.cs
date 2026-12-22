// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Daemon.Lifecycle;
using Foundry.Daemon.Logging;

namespace Foundry.Daemon.Tests.Lifecycle;

/// <summary>
/// IdleTimeoutMonitor tests. Uses a frozen clock and the
/// internal CheckOnceAsync seam so we don't have to wait real wall-clock
/// time, plus a single integration-style test that exercises the background
/// loop with a sub-second poll interval.
/// </summary>
public class IdleTimeoutMonitorTests
{
    private sealed class FrozenClock : IFileSystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2025, 1, 1, 12, 0, 0, TimeSpan.Zero);
        public void Advance(TimeSpan by) => UtcNow = UtcNow.Add(by);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-5)]
    [Trait("Category", "Unit")]
    public void Disabled_When_Timeout_IsNullOrNonPositive(int? minutes)
    {
        var clock = new FrozenClock();
        TimeSpan? timeout = minutes is null ? null : TimeSpan.FromMinutes(minutes.Value);

        var monitor = new IdleTimeoutMonitor(timeout, clock, _ => Task.CompletedTask);

        Assert.False(monitor.IsEnabled);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Enabled_When_Timeout_IsPositive()
    {
        var monitor = new IdleTimeoutMonitor(TimeSpan.FromMinutes(10), new FrozenClock(), _ => Task.CompletedTask);
        Assert.True(monitor.IsEnabled);
        Assert.Equal(TimeSpan.FromMinutes(10), monitor.Timeout);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_Disabled_IsNoOp_AndStopAsyncIsNoOp()
    {
        var clock = new FrozenClock();
        var calls = 0;
        var monitor = new IdleTimeoutMonitor(null, clock, _ => { calls++; return Task.CompletedTask; });

        monitor.Start(CancellationToken.None);
        await monitor.StopAsync();

        Assert.Equal(0, calls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckOnceAsync_Disabled_ReturnsFalse_AndDoesNotInvokeCallback()
    {
        var calls = 0;
        var monitor = new IdleTimeoutMonitor(null, new FrozenClock(), _ => { calls++; return Task.CompletedTask; });

        var fired = await monitor.CheckOnceAsync(CancellationToken.None);

        Assert.False(fired);
        Assert.Equal(0, calls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckOnceAsync_RecentActivity_DoesNotFire()
    {
        var clock = new FrozenClock();
        var calls = 0;
        var monitor = new IdleTimeoutMonitor(TimeSpan.FromMinutes(10), clock, _ => { calls++; return Task.CompletedTask; });

        clock.Advance(TimeSpan.FromMinutes(2));
        monitor.RecordIpcActivity();
        clock.Advance(TimeSpan.FromMinutes(5));   // 5 min since last activity, well below 10 min

        var fired = await monitor.CheckOnceAsync(CancellationToken.None);

        Assert.False(fired);
        Assert.Equal(0, calls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckOnceAsync_PastTimeout_FiresAndInvokesCallback()
    {
        var clock = new FrozenClock();
        var calls = 0;
        var monitor = new IdleTimeoutMonitor(TimeSpan.FromMinutes(10), clock, _ => { calls++; return Task.CompletedTask; });

        clock.Advance(TimeSpan.FromMinutes(15));   // exceeds 10 min idle window

        var fired = await monitor.CheckOnceAsync(CancellationToken.None);

        Assert.True(fired);
        Assert.Equal(1, calls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CheckOnceAsync_ModelActivity_ResetsIdle()
    {
        var clock = new FrozenClock();
        var calls = 0;
        var monitor = new IdleTimeoutMonitor(TimeSpan.FromMinutes(10), clock, _ => { calls++; return Task.CompletedTask; });

        clock.Advance(TimeSpan.FromMinutes(8));
        monitor.RecordModelActivity();             // resets the clock
        clock.Advance(TimeSpan.FromMinutes(5));    // only 5 min since reset

        var fired = await monitor.CheckOnceAsync(CancellationToken.None);

        Assert.False(fired);
        Assert.Equal(0, calls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LastActivity_TracksMostRecentRecordedTimestamp()
    {
        var clock = new FrozenClock();
        var monitor = new IdleTimeoutMonitor(TimeSpan.FromMinutes(10), clock, _ => Task.CompletedTask);

        var initial = monitor.LastActivity;
        clock.Advance(TimeSpan.FromMinutes(3));
        monitor.RecordIpcActivity();
        var afterIpc = monitor.LastActivity;
        clock.Advance(TimeSpan.FromMinutes(2));
        monitor.RecordModelActivity();
        var afterModel = monitor.LastActivity;

        Assert.True(afterIpc > initial);
        Assert.True(afterModel > afterIpc);
        await Task.CompletedTask;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Start_TwiceWhileEnabled_Throws()
    {
        var monitor = new IdleTimeoutMonitor(TimeSpan.FromMinutes(10), new FrozenClock(), _ => Task.CompletedTask, pollInterval: TimeSpan.FromHours(1));

        monitor.Start(CancellationToken.None);
        Assert.Throws<InvalidOperationException>(() => monitor.Start(CancellationToken.None));

        await monitor.StopAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunLoop_FiresShutdown_WhenIdleExceedsTimeout()
    {
        // Real clock + sub-second poll interval. Timeout shorter than the
        // background loop's first tick guarantees a single firing within ~1s.
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var monitor = new IdleTimeoutMonitor(
            timeout: TimeSpan.FromMilliseconds(50),
            clock: SystemFileSystemClock.Instance,
            onTimeout: _ => { tcs.TrySetResult(true); return Task.CompletedTask; },
            pollInterval: TimeSpan.FromMilliseconds(25));

        monitor.Start(CancellationToken.None);

        var fired = await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(5))) == tcs.Task && await tcs.Task;
        await monitor.StopAsync();

        Assert.True(fired);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisposeAsync_StopsBackgroundLoop()
    {
        var calls = 0;
        var monitor = new IdleTimeoutMonitor(
            TimeSpan.FromHours(1),
            SystemFileSystemClock.Instance,
            _ => { Interlocked.Increment(ref calls); return Task.CompletedTask; },
            pollInterval: TimeSpan.FromMilliseconds(20));
        monitor.Start(CancellationToken.None);

        await monitor.DisposeAsync();

        var snapshot = calls;
        await Task.Delay(100);
        Assert.Equal(snapshot, calls);   // no further firings after dispose
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Constructor_NullDependencies_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new IdleTimeoutMonitor(null, null!, _ => Task.CompletedTask));
        Assert.Throws<ArgumentNullException>(() => new IdleTimeoutMonitor(null, new FrozenClock(), null!));
    }
}
