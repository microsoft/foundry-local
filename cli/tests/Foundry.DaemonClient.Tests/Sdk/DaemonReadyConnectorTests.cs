// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.DaemonClient.Sdk;
using Foundry.DaemonClient.Tests.TestDoubles;

namespace Foundry.DaemonClient.Tests.Sdk;

[Trait("Category", "Unit")]
public class DaemonReadyConnectorTests
{
    [Fact]
    public async Task DaemonAvailable_DoesNotSpawn_AndSkipsWebUrlsPing()
    {
        var client = new FakeIpcClient();
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = true };
        var progress = new RecordingStartupProgressReporter();

        var result = await DaemonReadyConnector.AttachAsync(
            gateway, progress, CancellationToken.None);

        Assert.Same(client, result);
        Assert.Equal(1, gateway.TryConnectCount);
        Assert.Equal(0, gateway.ConnectCount);
        Assert.Equal(1, gateway.EnsureReadyCount);
        Assert.Equal(0, progress.SpawnStartedCount);
        Assert.Empty(progress.SpawnReadyCalls);
        Assert.Empty(client.Calls);
    }

    [Fact]
    public async Task DaemonNotAvailable_Spawns_FetchesWebUrls_AndReportsReady()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>(
            (_, _) => new DaemonWebUrlsResponse(new[] { "http://127.0.0.1:5273" }));
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = false };
        var progress = new RecordingStartupProgressReporter();

        var result = await DaemonReadyConnector.AttachAsync(
            gateway, progress, CancellationToken.None);

        Assert.Same(client, result);
        Assert.Equal(1, gateway.TryConnectCount);
        Assert.Equal(1, gateway.ConnectCount);
        Assert.Equal(1, gateway.EnsureReadyCount);
        Assert.Equal(1, progress.SpawnStartedCount);
        Assert.Single(progress.SpawnReadyCalls);
        Assert.Equal(new[] { "http://127.0.0.1:5273" }, progress.SpawnReadyCalls[0]);
        Assert.Single(client.Calls);
        Assert.Equal(IpcOps.DaemonWebUrls, client.Calls[0].OpId);
    }

    [Fact]
    public async Task EnsureReadyThrows_DisposesClient_AndRethrows()
    {
        var client = new FakeIpcClient();
        var gateway = new FakeFoundryDaemonGateway(client)
        {
            DaemonAvailable = true,
            EnsureReadyException = new InvalidOperationException("ready failed"),
        };
        var progress = new RecordingStartupProgressReporter();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DaemonReadyConnector.AttachAsync(gateway, progress, CancellationToken.None));

        Assert.True(client.Disposed);
        Assert.Empty(progress.SpawnReadyCalls);
    }

    [Fact]
    public async Task WebUrlsPingThrows_DisposesClient_AndRethrows()
    {
        var client = new FakeIpcClient();
        client.EnqueueException(new TimeoutException("urls"));
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = false };
        var progress = new RecordingStartupProgressReporter();

        await Assert.ThrowsAsync<TimeoutException>(() =>
            DaemonReadyConnector.AttachAsync(gateway, progress, CancellationToken.None));

        Assert.True(client.Disposed);
        Assert.Empty(progress.SpawnReadyCalls);
        Assert.Equal(1, progress.SpawnStartedCount);
    }
}
