// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk;
using NSubstitute;

namespace Foundry.Cli.Tests.Commands.Server;

[Trait("Category", "Unit")]
public class ServerStopCommandTests
{
    [Fact]
    public async Task Stop_CallsService_AndRendersConfirmation()
    {
        var server = Substitute.For<IServerService>();

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "stop" });

        Assert.Equal(0, exit);
        await server.Received(1).StopAsync(Arg.Any<CancellationToken>());
        Assert.Contains("Server stopped", console.Output);
    }

    [Fact]
    public async Task Stop_AlreadyStopped_StillExitsZero()
    {
        // The service contract is idempotent — surface that contract through
        // the CLI even when StopAsync silently returns without contacting a
        // daemon.
        var server = Substitute.For<IServerService>();
        server.StopAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "stop" });

        Assert.Equal(0, exit);
    }
}
