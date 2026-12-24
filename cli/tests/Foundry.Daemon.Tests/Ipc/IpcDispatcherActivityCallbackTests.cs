// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Errors;
using Foundry.Daemon.Ipc;

namespace Foundry.Daemon.Tests.Ipc;

/// <summary>
/// Verifies the dispatcher's activity-callback hook used by the
/// idle-timeout monitor.
/// </summary>
[Trait("Category", "Unit")]
public class IpcDispatcherActivityCallbackTests
{
    private sealed class StubStateProvider : IDaemonStateProvider
    {
        public DaemonState CurrentState { get; set; } = DaemonState.Ready;
        public string? StartupFailureDiagnostic { get; set; }
    }

    private sealed class NullChannel : IIpcResponseChannel
    {
        public Task SendErrorAsync(string c, string o, string k, string m, JsonElement p, CancellationToken ct) => Task.CompletedTask;
        public Task SendResponseAsync(string c, string o, JsonElement r, CancellationToken ct) => Task.CompletedTask;
        public Task SendProgressAsync(string c, string o, string s, double? pct, string? msg, JsonElement p, CancellationToken ct) => Task.CompletedTask;
        public Task SendStreamEventAsync(string c, string o, string e, JsonElement p, CancellationToken ct) => Task.CompletedTask;
    }

    private static IpcRequest MakeRequest(string opId)
        => new IpcRequest(opId, JsonDocument.Parse("{}").RootElement) { CorrelationId = "cid-1" };

    [Fact]
    public async Task Activity_callback_invoked_once_per_dispatch()
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        var calls = 0;
        dispatcher.SetActivityCallback(() => calls++);

        await dispatcher.DispatchAsync(MakeRequest("no.such.op"), new NullChannel(), CancellationToken.None);
        await dispatcher.DispatchAsync(MakeRequest("no.such.op"), new NullChannel(), CancellationToken.None);

        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Activity_callback_invoked_even_for_rejected_requests()
    {
        // Idle-timeout intent: any IPC traffic counts as activity, including
        // requests rejected because the daemon isn't yet Ready.
        var dispatcher = new IpcDispatcher(new StubStateProvider { CurrentState = DaemonState.Initializing });
        var calls = 0;
        dispatcher.SetActivityCallback(() => calls++);

        await dispatcher.DispatchAsync(MakeRequest(IpcOpRegistry.CatalogList), new NullChannel(), CancellationToken.None);

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Dispatch_does_not_throw_when_callback_is_unset()
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        // No SetActivityCallback call.

        await dispatcher.DispatchAsync(MakeRequest("no.such.op"), new NullChannel(), CancellationToken.None);
    }

    [Fact]
    public async Task SetActivityCallback_replaces_previous_registration()
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        var first = 0;
        var second = 0;
        dispatcher.SetActivityCallback(() => first++);
        dispatcher.SetActivityCallback(() => second++);

        await dispatcher.DispatchAsync(MakeRequest("no.such.op"), new NullChannel(), CancellationToken.None);

        Assert.Equal(0, first);
        Assert.Equal(1, second);
    }

    [Fact]
    public async Task SetActivityCallback_null_clears_callback()
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        var calls = 0;
        dispatcher.SetActivityCallback(() => calls++);
        dispatcher.SetActivityCallback(null);

        await dispatcher.DispatchAsync(MakeRequest("no.such.op"), new NullChannel(), CancellationToken.None);

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task Throwing_callback_does_not_break_dispatch()
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        dispatcher.SetActivityCallback(() => throw new InvalidOperationException("boom"));

        // Dispatch must complete normally despite the throwing callback.
        await dispatcher.DispatchAsync(MakeRequest("no.such.op"), new NullChannel(), CancellationToken.None);
    }
}
