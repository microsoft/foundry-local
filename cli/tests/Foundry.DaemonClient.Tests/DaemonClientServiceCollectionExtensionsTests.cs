// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk;
using Foundry.DaemonClient.Gateway;
using Foundry.DaemonClient.Process;
using Foundry.DaemonClient.Sdk;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.DaemonClient.Tests;

public class DaemonClientServiceCollectionExtensionsTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void AddFoundryDaemonClient_RegistersAllExpectedServices()
    {
        var services = new ServiceCollection();
        services.AddFoundryDaemonClient();
        using var provider = services.BuildServiceProvider();

        Assert.NotNull(provider.GetRequiredService<IFoundryDaemonGateway>());
        Assert.NotNull(provider.GetRequiredService<DaemonGatewayOptions>());
        Assert.NotNull(provider.GetRequiredService<IDaemonAddressProvider>());
        Assert.NotNull(provider.GetRequiredService<IDaemonSpawnLock>());
        Assert.NotNull(provider.GetRequiredService<IProcessLauncher>());
        Assert.NotNull(provider.GetRequiredService<DaemonProcessLauncher>());
        Assert.IsType<SystemDaemonProcessMonitor>(provider.GetRequiredService<IDaemonProcessMonitor>());
        var connector = provider.GetRequiredService<IIpcClientConnector>();
        Assert.IsType<IpcClientConnector>(connector);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AddFoundryDaemonClient_RegistersIpcServiceImplementations()
    {
        var services = new ServiceCollection();
        services.AddFoundryDaemonClient();
        using var provider = services.BuildServiceProvider();

        Assert.IsType<IpcModelCatalogService>(provider.GetRequiredService<IModelCatalogService>());
        Assert.IsType<IpcChatService>(provider.GetRequiredService<IChatService>());
        Assert.IsType<IpcServerService>(provider.GetRequiredService<IServerService>());
        Assert.IsType<IpcAudioService>(provider.GetRequiredService<IAudioService>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AddFoundryDaemonClient_IsSideEffectFree_DoesNotSpawnDaemon()
    {
        // DI registration alone must never spawn the daemon. We verify this
        // by checking that resolution does not invoke the
        // process launcher — even when the gateway itself is resolved.
        var services = new ServiceCollection();
        services.AddFoundryDaemonClient();
        var spy = new SpyLauncher();
        services.AddSingleton<IProcessLauncher>(spy);

        using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IFoundryDaemonGateway>();
        provider.GetRequiredService<IModelCatalogService>();
        provider.GetRequiredService<IServerService>();
        provider.GetRequiredService<IChatService>();
        provider.GetRequiredService<IAudioService>();

        Assert.Equal(0, spy.LaunchCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AddFoundryDaemonClient_GatewayIsSingleton()
    {
        var services = new ServiceCollection();
        services.AddFoundryDaemonClient();
        using var provider = services.BuildServiceProvider();

        var a = provider.GetRequiredService<IFoundryDaemonGateway>();
        var b = provider.GetRequiredService<IFoundryDaemonGateway>();
        Assert.Same(a, b);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void AddFoundryDaemonClient_ReplacesPriorCatalogRegistration()
    {
        // The daemon-client registration must replace any earlier in-process
        // catalog implementation with the IPC-backed one.
        var services = new ServiceCollection();
        services.AddSingleton<IModelCatalogService, FakeInProcessCatalog>();
        services.AddFoundryDaemonClient();
        using var provider = services.BuildServiceProvider();

        Assert.IsType<IpcModelCatalogService>(provider.GetRequiredService<IModelCatalogService>());
    }

    private sealed class SpyLauncher : IProcessLauncher
    {
        public int LaunchCount { get; private set; }
        public int Launch(string executablePath, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            LaunchCount++;
            return 1;
        }
    }

    private sealed class FakeInProcessCatalog : IModelCatalogService
    {
        public Task<IReadOnlyList<Foundry.Core.Sdk.Dtos.ModelListItem>> ListAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Foundry.Core.Sdk.Dtos.ModelVariantRow>> ListVariantsAsync(
            bool includeCachePath = false,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Foundry.Core.Sdk.Dtos.ModelListItem>> ListCachedAsync(
            bool includeCachePath = false,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<IReadOnlyList<Foundry.Core.Sdk.Dtos.ModelListItem>> ListLoadedAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Foundry.Core.Sdk.Dtos.ModelDetail?> GetAsync(string aliasOrId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task DownloadAsync(string aliasOrId, IProgress<double>? progress = null, bool force = false, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task LoadAsync(string aliasOrId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task UnloadAsync(string aliasOrId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task RemoveFromCacheAsync(string aliasOrId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
