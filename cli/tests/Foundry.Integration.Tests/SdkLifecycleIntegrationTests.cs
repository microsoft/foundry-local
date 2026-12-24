// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk;
using Foundry.DaemonClient;
using Foundry.DaemonClient.Process;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.Integration.Tests;

/// <summary>
/// End-to-end DI lifecycle for SDK-backed services through the daemon client.
/// </summary>
public sealed class SdkLifecycleIntegrationTests
{
    [Fact]
    public async Task AddFoundryDaemonClient_Registers_Lazy_Services()
    {
        var launcher = new SpyLauncher();
        var services = new ServiceCollection();
        services.AddFoundryDaemonClient();
        services.AddSingleton<IProcessLauncher>(launcher);

        await using var provider = services.BuildServiceProvider();

        var catalog = provider.GetRequiredService<IModelCatalogService>();
        Assert.NotNull(catalog);
        Assert.Equal(0, launcher.LaunchCount);
    }

    [Fact]
    public async Task Provider_Dispose_Does_Not_Throw_When_Daemon_Was_Never_Started()
    {
        var launcher = new SpyLauncher();
        var services = new ServiceCollection();
        services.AddFoundryDaemonClient();
        services.AddSingleton<IProcessLauncher>(launcher);

        var provider = services.BuildServiceProvider();
        _ = provider.GetRequiredService<IModelCatalogService>();

        await provider.DisposeAsync();
        Assert.Equal(0, launcher.LaunchCount);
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
}
