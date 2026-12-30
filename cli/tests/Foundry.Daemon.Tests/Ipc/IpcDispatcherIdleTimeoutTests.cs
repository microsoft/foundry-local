// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Daemon.Ipc;
using Foundry.Daemon.Logging;
using NSubstitute;
using IdleTimeoutMonitor = Foundry.Daemon.Lifecycle.IdleTimeoutMonitor;

namespace Foundry.Daemon.Tests.Ipc;

[Trait("Category", "Unit")]
public sealed class IpcDispatcherIdleTimeoutTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task IdleWindowStartsWhenLastOverlappingDispatchCompletes()
    {
        var clock = new FrozenClock();
        await using var monitor = new IdleTimeoutMonitor(Timeout, clock, _ => Task.CompletedTask);
        var dispatcher = CreateDispatcher(monitor);
        var channel = Substitute.For<IIpcResponseChannel>();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.RegisterHandler(IpcOpRegistry.CatalogList, (request, _, _) =>
            request.CorrelationId == "first" ? first.Task : second.Task);

        var firstDispatch = dispatcher.DispatchAsync(Request("first"), channel, CancellationToken.None);
        clock.Advance(Timeout);
        Assert.False(await monitor.CheckOnceAsync(CancellationToken.None));

        var secondDispatch = dispatcher.DispatchAsync(Request("second"), channel, CancellationToken.None);
        first.SetResult();
        await firstDispatch;
        clock.Advance(Timeout);
        Assert.False(await monitor.CheckOnceAsync(CancellationToken.None));

        second.SetResult();
        await secondDispatch;
        clock.Advance(Timeout - TimeSpan.FromSeconds(1));
        Assert.False(await monitor.CheckOnceAsync(CancellationToken.None));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await monitor.CheckOnceAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancelledOrFaultedDispatchDoesNotKeepDaemonBusy(bool cancel)
    {
        var clock = new FrozenClock();
        await using var monitor = new IdleTimeoutMonitor(Timeout, clock, _ => Task.CompletedTask);
        var dispatcher = CreateDispatcher(monitor);
        var channel = Substitute.For<IIpcResponseChannel>();
        using var cts = new CancellationTokenSource();
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        dispatcher.RegisterHandler(IpcOpRegistry.CatalogList, (_, _, ct) => pending.Task.WaitAsync(ct));

        var dispatch = dispatcher.DispatchAsync(Request(), channel, cts.Token);
        clock.Advance(Timeout);
        Assert.False(await monitor.CheckOnceAsync(CancellationToken.None));
        if (cancel)
        {
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dispatch);
        }
        else
        {
            pending.SetException(new InvalidOperationException("Request failed."));
            await dispatch;
        }

        Assert.False(await monitor.CheckOnceAsync(CancellationToken.None));
        clock.Advance(Timeout);
        Assert.True(await monitor.CheckOnceAsync(CancellationToken.None));
    }

    [Fact]
    public async Task IdleCommitRejectsWorkBeforeDaemonStateChanges()
    {
        var clock = new FrozenClock();
        await using var monitor = new IdleTimeoutMonitor(Timeout, clock, _ => Task.CompletedTask);
        var dispatcher = CreateDispatcher(monitor);
        var channel = Substitute.For<IIpcResponseChannel>();
        dispatcher.RegisterHandler(IpcOpRegistry.CatalogList, (_, _, _) =>
            throw new InvalidOperationException("Handler should not be reached."));

        clock.Advance(Timeout);
        Assert.True(await monitor.CheckOnceAsync(CancellationToken.None));
        await dispatcher.DispatchAsync(Request(), channel, CancellationToken.None);

        await channel.Received(1).SendErrorAsync("request", IpcOpRegistry.CatalogList,
            IpcErrorKinds.DaemonShuttingDown, Arg.Any<string>(), Arg.Any<JsonElement>(), CancellationToken.None);
    }

    private static IpcDispatcher CreateDispatcher(IdleTimeoutMonitor monitor)
    {
        var state = Substitute.For<IDaemonStateProvider>();
        state.CurrentState.Returns(DaemonState.Ready);
        return new IpcDispatcher(state, logger: null, idleMonitor: monitor);
    }

    private static IpcRequest Request(string id = "request") =>
        new(IpcOpRegistry.CatalogList, JsonSerializer.SerializeToElement(new EmptyArgs())) { CorrelationId = id };

    private sealed class FrozenClock : IFileSystemClock
    {
        public DateTimeOffset UtcNow { get; private set; } = DateTimeOffset.UnixEpoch;
        public void Advance(TimeSpan by) => UtcNow += by;
    }
}
