// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Config;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Gateway;
using Foundry.DaemonClient.Sdk;
using Foundry.DaemonClient.Tests.TestDoubles;
using NSubstitute;

namespace Foundry.DaemonClient.Tests.Sdk;

[Trait("Category", "Unit")]
public class DaemonReadyConnectorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SdkServices_ForwardAllResolvedConfigValuesOnSpawn(bool useCatalog)
    {
        var config = Substitute.For<IConfigResolver>();
        config.ResolveServerPortOverride().Returns(0);
        config.ResolveIdleTimeout().Returns(TimeSpan.FromMinutes(7));
        config.ResolveCacheDirectory().Returns(@"C:\Models");
        config.ResolveLogLevel().Returns("debug");
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>(
            (_, _) => new DaemonWebUrlsResponse(Array.Empty<string>()));
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = false };

        if (useCatalog)
        {
            client.EnqueueResponse<EmptyArgs, IReadOnlyList<ModelListItem>>(
                (_, _) => Array.Empty<ModelListItem>());
            await new IpcModelCatalogService(gateway, config: config).ListAsync();
        }
        else
        {
            await new IpcServerService(gateway, config: config).StartAsync();
        }

        Assert.Equal(
            new DaemonSpawnOptions(0, TimeSpan.FromMinutes(7), @"C:\Models", "debug"),
            Assert.Single(gateway.ConnectSpawnOptions));
    }

    [Fact]
    public async Task DaemonAvailable_DoesNotSpawn_AndSkipsWebUrlsPing()
    {
        var client = new FakeIpcClient();
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = true };
        var progress = new RecordingStartupProgressReporter();

        var result = await DaemonReadyConnector.AttachAsync(
            gateway, progress, spawnOptions: null, CancellationToken.None);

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
            gateway, progress, spawnOptions: null, CancellationToken.None);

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
    public async Task ForwardsSpawnOptions_ToConnectAsync_WhenSpawning()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>(
            (_, _) => new DaemonWebUrlsResponse(Array.Empty<string>()));
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = false };
        var progress = new RecordingStartupProgressReporter();
        var spawnOptions = new DaemonSpawnOptions(Port: 1234, IdleTimeout: TimeSpan.FromMinutes(5), CacheDirectory: "C:\\cache");

        await DaemonReadyConnector.AttachAsync(gateway, progress, spawnOptions, CancellationToken.None);

        Assert.Single(gateway.ConnectSpawnOptions);
        Assert.Equal(spawnOptions, gateway.ConnectSpawnOptions[0]);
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
            DaemonReadyConnector.AttachAsync(gateway, progress, spawnOptions: null, CancellationToken.None));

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
            DaemonReadyConnector.AttachAsync(gateway, progress, spawnOptions: null, CancellationToken.None));

        Assert.True(client.Disposed);
        Assert.Empty(progress.SpawnReadyCalls);
        Assert.Equal(1, progress.SpawnStartedCount);
    }
}
