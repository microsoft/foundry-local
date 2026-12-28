// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk;
using Foundry.Daemon.Sdk;
using NSubstitute;

namespace Foundry.Daemon.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class ChatSessionRegistryTests
{
    [Fact]
    public async Task PendingCreations_CountTowardCapacity()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            await release.Task;
            return Substitute.For<IChatSession>();
        });
        await using var registry = new ChatSessionRegistry(chat);
        var pending = Enumerable.Range(0, 64)
            .Select(i => registry.AcquireAsync($"session-{i}", $"alias-{i}", $"model-{i}"))
            .ToArray();
        try
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                registry.AcquireAsync("overflow", "other", "other-id").WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Contains("limit", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            release.TrySetResult();
            foreach (var operation in await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(5)))
            {
                await operation.DisposeAsync();
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedCreation_ReclaimsReservationAndAllowsSameIdRetry(bool cancel)
    {
        var release = new TaskCompletionSource<IChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync("broken", Arg.Any<CancellationToken>())
            .Returns(call => release.Task.WaitAsync(call.Arg<CancellationToken>()));
        chat.CreateSessionAsync("working", Arg.Any<CancellationToken>()).Returns(Substitute.For<IChatSession>());
        await using var registry = new ChatSessionRegistry(chat);
        using var cts = new CancellationTokenSource();
        var pending = registry.AcquireAsync("session", "broken", "broken-id", cts.Token);
        var close = registry.CloseAsync("session", CancellationToken.None);
        if (cancel)
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        else
        {
            release.SetException(new IOException("load failed"));
            await Assert.ThrowsAsync<IOException>(() => pending);
        }
        await close.WaitAsync(TimeSpan.FromSeconds(5));
        await using var retry = await registry.AcquireAsync("session", "working", "working-id");
        for (var i = 1; i < 64; i++)
        {
            await using var operation = await registry.AcquireAsync($"session-{i}", "working", "working-id");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnloadDuringCreation_WaitsForCreationAndDisposesSession(bool useResolvedCreation)
    {
        var release = new TaskCompletionSource<IChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync("cold", Arg.Any<CancellationToken>()).Returns(release.Task);
        var session = Substitute.For<IChatSession>();
        await using var registry = new ChatSessionRegistry(chat);
        var pending = useResolvedCreation
            ? registry.AcquireAsync("session", "cold", "cold-id", true, _ => release.Task)
            : registry.AcquireAsync("session", "cold", "cold-id");
        var unloaded = false;
        var unload = registry.CloseModelAsync("cold-id", _ =>
        {
            unloaded = true;
            return Task.CompletedTask;
        }, CancellationToken.None);
        Assert.False(unload.IsCompleted);
        release.SetResult(session);
        try
        {
            await using var operation = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (InvalidOperationException)
        {
        }
        await unload.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(unloaded);
        await session.Received(1).DisposeAsync();
        await chat.Received(useResolvedCreation ? 0 : 1).CreateSessionAsync("cold", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ColdCreation_DoesNotBlockOtherModels()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync("warm", Arg.Any<CancellationToken>()).Returns(Substitute.For<IChatSession>());
        chat.CreateSessionAsync("cold", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            started.TrySetResult();
            return release.Task;
        });
        await using var registry = new ChatSessionRegistry(chat);
        var warm = await registry.AcquireAsync("warm-session", "warm", "warm-id");
        var cold = registry.AcquireAsync("cold-session", "cold", "cold-id");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await warm.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await using var next = await registry.AcquireAsync("warm-session", "warm", "warm-id")
                .WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            release.TrySetResult(Substitute.For<IChatSession>());
            await using var created = await cold.WaitAsync(TimeSpan.FromSeconds(5));
            await warm.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloseDuringCreation_WaitsAndDisposesCreatedSession(bool disposeRegistry)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IChatSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = Substitute.For<IChatSession>();
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync("cold", Arg.Any<CancellationToken>()).Returns(_ =>
        {
            started.TrySetResult();
            return release.Task;
        });
        await using var registry = new ChatSessionRegistry(chat);
        var acquire = registry.AcquireAsync("cold-session", "cold", "cold-id");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var close = disposeRegistry
            ? registry.DisposeAsync().AsTask()
            : registry.CloseAsync("cold-session", CancellationToken.None);
        Assert.False(close.IsCompleted);
        release.SetResult(session);
        try
        {
            await using var operation = await acquire.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (InvalidOperationException)
        {
        }
        await close.WaitAsync(TimeSpan.FromSeconds(5));
        await session.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task IdleCleanup_ProtectsActiveAndQueuedOperations_AndStartsIdleTimeOnRelease()
    {
        var clock = new ManualClock();
        var session = Substitute.For<IChatSession>();
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync("phi", Arg.Any<CancellationToken>()).Returns(session);
        await using var registry = new ChatSessionRegistry(chat, clock);
        var active = await registry.AcquireAsync("session", "phi", "phi-id");
        using var cancellation = new CancellationTokenSource();
        var cancelled = registry.AcquireAsync("session", "phi", "phi-id", cancellation.Token);
        var queued = registry.AcquireAsync("session", "phi", "phi-id");
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);

        clock.Advance(TimeSpan.FromHours(1));
        await registry.CleanupIdleSessionsAsync();
        await session.DidNotReceive().DisposeAsync();
        await active.DisposeAsync();
        await using var next = await queued.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromHours(1));
        await registry.CleanupIdleSessionsAsync();
        await session.DidNotReceive().DisposeAsync();
        await next.DisposeAsync();

        clock.Advance(TimeSpan.FromMinutes(14));
        await registry.CleanupIdleSessionsAsync();
        await session.DidNotReceive().DisposeAsync();
        clock.Advance(TimeSpan.FromMinutes(1));
        await registry.CleanupIdleSessionsAsync();
        await session.Received(1).DisposeAsync();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            registry.AcquireAsync("session", "phi", "phi-id", allowCreate: false));
        Assert.Contains("expired", error.Message);
        await chat.Received(1).CreateSessionAsync("phi", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Timer_CleansAbandonedSessionWithoutAnotherRequest_AndStopsOnDisposal()
    {
        var clock = new ManualClock();
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = Substitute.For<IChatSession>();
#pragma warning disable CA2012 // Configure the substitute's ValueTask without invoking native disposal.
        session.DisposeAsync().Returns(_ => { disposed.TrySetResult(); return ValueTask.CompletedTask; });
#pragma warning restore CA2012
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync("phi", Arg.Any<CancellationToken>()).Returns(session);
        await using var registry = new ChatSessionRegistry(chat, clock);
        await using (var operation = await registry.AcquireAsync("abandoned", "phi", "phi-id"))
        {
        }
        clock.Advance(TimeSpan.FromMinutes(16));
        clock.Tick();
        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await registry.DisposeAsync();
        await session.Received(1).DisposeAsync();
        Assert.True(clock.TimerDisposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => registry.AcquireAsync("new", "phi", "phi-id"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task IdleCleanup_ConcurrentCloseOrUnload_DisposesOnce(bool unload, bool failDisposal)
    {
        var clock = new ManualClock();
        var disposing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var session = Substitute.For<IChatSession>();
#pragma warning disable CA2012 // Configure the substitute's ValueTask without invoking native disposal.
        session.DisposeAsync().Returns(_ => { disposing.TrySetResult(); return new ValueTask(release.Task); });
#pragma warning restore CA2012
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync("phi", Arg.Any<CancellationToken>()).Returns(session);
        await using var registry = new ChatSessionRegistry(chat, clock);
        await using (var operation = await registry.AcquireAsync("abandoned", "phi", "phi-id"))
        {
        }
        clock.Advance(TimeSpan.FromMinutes(15));
        var cleanup = registry.CleanupIdleSessionsAsync();
        await disposing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var unloaded = false;
        var close = unload
            ? registry.CloseModelAsync("phi-id", _ => { unloaded = true; return Task.CompletedTask; }, CancellationToken.None)
            : registry.CloseAsync("abandoned", CancellationToken.None);
        Assert.False(close.IsCompleted);
        Assert.False(unloaded);
        if (failDisposal)
        {
            release.SetException(new InvalidOperationException("native disposal failed"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => cleanup.WaitAsync(TimeSpan.FromSeconds(5)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => close.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        else
        {
            release.SetResult();
            await Task.WhenAll(close, cleanup).WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(unload && !failDisposal, unloaded);
        await session.Received(1).DisposeAsync();
    }

    [Fact]
    public async Task Capacity_RejectsNewSessions_ButAllowsExistingSessionsAndReclaimsClosedSlots()
    {
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ => Substitute.For<IChatSession>());
        await using var registry = new ChatSessionRegistry(chat);
        for (var i = 0; i < 64; i++)
        {
            await using var operation = await registry.AcquireAsync($"{i}", "phi", "phi-id", CancellationToken.None);
        }

        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var overflow = await registry.AcquireAsync("overflow", "phi", "phi-id", CancellationToken.None);
        });
        Assert.Contains("limit", error.Message, StringComparison.OrdinalIgnoreCase);
        await using (var existing = await registry.AcquireAsync("0", "phi", "phi-id", CancellationToken.None))
        {
        }
        await registry.CloseAsync("0", CancellationToken.None);
        await using var replacement = await registry.AcquireAsync("replacement", "phi", "phi-id", CancellationToken.None);
        await chat.Received(65).CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    private sealed class ManualClock : TimeProvider
    {
        private long _timestamp;
        private ManualTimer? _timer;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public bool TimerDisposed => _timer?.Disposed == true;
        public void Advance(TimeSpan elapsed) => _timestamp += elapsed.Ticks;
        public void Tick() => _timer!.Tick();
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Assert.Equal(TimeSpan.FromMinutes(1), period);
            return _timer = new ManualTimer(callback, state);
        }

        private sealed class ManualTimer(TimerCallback callback, object? state) : ITimer
        {
            public bool Disposed { get; private set; }
            public void Tick()
            {
                if (!Disposed)
                {
                    callback(state);
                }
            }
            public bool Change(TimeSpan dueTime, TimeSpan period) => !Disposed;
            public void Dispose() => Disposed = true;
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }
}
