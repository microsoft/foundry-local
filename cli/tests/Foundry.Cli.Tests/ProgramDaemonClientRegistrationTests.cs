// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk;
using Foundry.DaemonClient.Sdk;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.Cli.Tests;

public sealed class ProgramDaemonClientRegistrationTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void ConfigureServices_Uses_DaemonClient_For_SdkBackedServices()
    {
        using var provider = Program.ConfigureServices();

        Assert.IsType<IpcModelCatalogService>(provider.GetRequiredService<IModelCatalogService>());
        Assert.IsType<IpcChatService>(provider.GetRequiredService<IChatService>());
        Assert.IsType<IpcServerService>(provider.GetRequiredService<IServerService>());
    }
}
