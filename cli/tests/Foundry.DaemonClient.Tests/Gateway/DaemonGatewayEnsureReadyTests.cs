// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.DaemonClient.Gateway;
using Foundry.DaemonClient.Process;
using Foundry.DaemonClient.Sdk;
using Foundry.DaemonClient.Tests.TestDoubles;

namespace Foundry.DaemonClient.Tests.Gateway;

public class DaemonGatewayEnsureReadyTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureReadyAsync_AlreadyReady_ReturnsImmediately_WithoutSubscribing()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonStatusResponse>(
            (_, _) => new DaemonStatusResponse(DaemonState.Ready, null));

        var gateway = NewGateway();
        await gateway.EnsureReadyAsync(client, startupEventSink: null, CancellationToken.None);

        Assert.Single(client.Calls);
        Assert.Equal("daemon.status", client.Calls[0].OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureReadyAsync_FailedState_Throws_WithDiagnostic()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonStatusResponse>(
            (_, _) => new DaemonStatusResponse(DaemonState.Failed, "EP install failed: out of disk."));

        var gateway = NewGateway();
        var ex = await Assert.ThrowsAsync<DaemonStartupFailedException>(
            () => gateway.EnsureReadyAsync(client, null, CancellationToken.None));
        Assert.Contains("EP install failed", ex.Message);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureReadyAsync_StoppingState_ThrowsDaemonShuttingDown()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonStatusResponse>(
            (_, _) => new DaemonStatusResponse(DaemonState.Stopping, null));

        var gateway = NewGateway();
        await Assert.ThrowsAsync<DaemonShuttingDownException>(
            () => gateway.EnsureReadyAsync(client, null, CancellationToken.None));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureReadyAsync_Initializing_PumpsEvents_RelaysToSink_AndReturnsOnReady()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonStatusResponse>(
            (_, _) => new DaemonStatusResponse(DaemonState.Initializing, null));
        client.EnqueueStream<DaemonStartupSubscribeArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.StreamEvent(opId, new DaemonStartupEvent
                {
                    Kind = "ep-progress",
                    State = DaemonState.Initializing,
                    EpName = "CUDAExecutionProvider",
                    Percent = 42.0,
                }, IpcDtosJsonContext.Default.DaemonStartupEvent),
                FakeIpcClient.StreamEvent(opId, new DaemonStartupEvent
                {
                    Kind = "ep-progress",
                    State = DaemonState.Initializing,
                    EpName = "CUDAExecutionProvider",
                    Percent = 100.0,
                }, IpcDtosJsonContext.Default.DaemonStartupEvent),
                FakeIpcClient.StreamEvent(opId, new DaemonStartupEvent
                {
                    Kind = "state",
                    State = DaemonState.Ready,
                }, IpcDtosJsonContext.Default.DaemonStartupEvent),
            }, ct));

        var sink = new RecordingProgress<DaemonStartupEvent>();
        var gateway = NewGateway();

        await gateway.EnsureReadyAsync(client, sink, CancellationToken.None);

        Assert.Equal(3, sink.Items.Count);
        Assert.Equal("CUDAExecutionProvider", sink.Items[0].EpName);
        Assert.Equal(DaemonState.Ready, sink.Items[^1].State);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureReadyAsync_FinalReadyResponse_Returns_WhenReadyEventWasNotObserved()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonStatusResponse>(
            (_, _) => new DaemonStatusResponse(DaemonState.Initializing, null));
        client.EnqueueStream<DaemonStartupSubscribeArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Response(
                    opId,
                    new DaemonStatusResponse(DaemonState.Ready, null),
                    IpcDtosJsonContext.Default.DaemonStatusResponse),
            }, ct));

        var gateway = NewGateway();

        await gateway.EnsureReadyAsync(client, startupEventSink: null, CancellationToken.None);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureReadyAsync_StreamFailedTransition_Throws_WithDiagnostic()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonStatusResponse>(
            (_, _) => new DaemonStatusResponse(DaemonState.Initializing, null));
        client.EnqueueStream<DaemonStartupSubscribeArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.StreamEvent(opId, new DaemonStartupEvent
                {
                    Kind = "state",
                    State = DaemonState.Failed,
                    Diagnostic = "SDK CreateAsync threw: missing onnxruntime.dll",
                }, IpcDtosJsonContext.Default.DaemonStartupEvent),
            }, ct));

        var gateway = NewGateway();
        var ex = await Assert.ThrowsAsync<DaemonStartupFailedException>(
            () => gateway.EnsureReadyAsync(client, null, CancellationToken.None));
        Assert.Contains("missing onnxruntime.dll", ex.Message);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureReadyAsync_ErrorFrame_Throws_StartupFailed()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonStatusResponse>(
            (_, _) => new DaemonStatusResponse(DaemonState.Initializing, null));
        client.EnqueueStream<DaemonStartupSubscribeArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Error(opId, "STARTUP_ERROR", "EP download timed out"),
            }, ct));

        var gateway = NewGateway();
        var ex = await Assert.ThrowsAsync<DaemonStartupFailedException>(
            () => gateway.EnsureReadyAsync(client, null, CancellationToken.None));
        Assert.Contains("EP download timed out", ex.Message);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task EnsureReadyAsync_StreamClosed_WithoutTerminalState_ThrowsDaemonUnreachable()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonStatusResponse>(
            (_, _) => new DaemonStatusResponse(DaemonState.Initializing, null));
        client.EnqueueStream<DaemonStartupSubscribeArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(Array.Empty<IpcMessage>(), ct));

        var gateway = NewGateway();
        await Assert.ThrowsAsync<DaemonUnreachableException>(
            () => gateway.EnsureReadyAsync(client, null, CancellationToken.None));
    }

    private static DaemonGateway NewGateway()
    {
        var addr = new ConstAddressProvider();
        var connector = new NullConnector();
        var spawnLock = new NoopLock();
        var launcher = new NoopLauncher();
        return new DaemonGateway(
            addr, connector, spawnLock,
            new DaemonProcessLauncher(launcher, () => Path.Combine(AppContext.BaseDirectory, "foundry")),
            new DaemonGatewayOptions
            {
                StartupInactivityTimeout = TimeSpan.FromSeconds(5),
            });
    }

    private sealed class ConstAddressProvider : IDaemonAddressProvider
    {
        public DaemonAddress GetAddress() => DaemonAddress.ForCurrentUser();
    }

    private sealed class NullConnector : IIpcClientConnector
    {
        public Task<IIpcClient?> TryConnectAsync(DaemonAddress address, CancellationToken cancellationToken)
            => Task.FromResult<IIpcClient?>(null);
    }

    private sealed class NoopLock : IDaemonSpawnLock
    {
        public Task<IDisposable?> TryAcquireAsync(TimeSpan timeout, CancellationToken cancellationToken)
            => Task.FromResult<IDisposable?>(new Empty());
        private sealed class Empty : IDisposable { public void Dispose() { } }
    }

    private sealed class NoopLauncher : IProcessLauncher
    {
        public int Launch(string executablePath, IReadOnlyList<string> arguments, CancellationToken ct) => 1;
    }

    private sealed class RecordingProgress<T> : IProgress<T>
    {
        public List<T> Items { get; } = new();
        public void Report(T value) => Items.Add(value);
    }
}
