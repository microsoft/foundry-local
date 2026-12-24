// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using NSubstitute;

namespace Foundry.Cli.Tests.Commands.Server;

[Trait("Category", "Unit")]
public class ServerRestartCommandTests
{
    private static IServerService NewServer(IReadOnlyList<string>? urls = null)
    {
        var server = Substitute.For<IServerService>();
        server.RestartAsync(Arg.Any<DaemonSpawnOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new ServerStatus
            {
                State = Foundry.Core.Errors.DaemonState.Ready,
                Running = true,
                Urls = urls ?? new[] { "http://127.0.0.1:5273" },
            });
        return server;
    }

    [Fact]
    public async Task Restart_StopsThenStarts_AndRendersConfirmation()
    {
        var server = Substitute.For<IServerService>();
        server.RestartAsync(Arg.Any<DaemonSpawnOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new ServerStatus
                {
                    State = Foundry.Core.Errors.DaemonState.Ready,
                    Running = true,
                    Urls = new[] { "http://127.0.0.1:5273" },
                }));

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "restart" });

        Assert.Equal(0, exit);
        await server.Received(1).RestartAsync(
            Arg.Is<DaemonSpawnOptions?>(o => o == null),
            Arg.Any<CancellationToken>());
        Assert.Contains("Server restarted", console.Output);
        // URLs are rendered by DaemonStartupProgressReporterAdapter on the
        // spawn path in production; the command itself must not duplicate
        // them. The adapter isn't wired into this test harness, so we
        // explicitly assert no URL leaks from the command body.
        Assert.DoesNotContain("http://127.0.0.1:5273", console.Output);
    }

    [Fact]
    public async Task Restart_NoArgs_DoesNotPassSpawnOptions()
    {
        var server = NewServer();

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "restart" });

        Assert.Equal(0, exit);
        await server.Received(1).RestartAsync(
            Arg.Is<DaemonSpawnOptions?>(o => o == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Restart_WithPortAndIdleTimeout_PassesStartOptions()
    {
        var server = NewServer();

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "restart", "--port", "6000", "--idle-timeout", "10" });

        Assert.Equal(0, exit);
        await server.Received(1).RestartAsync(
            Arg.Is<DaemonSpawnOptions?>(o =>
                o != null &&
                o.Port == 6000 &&
                o.IdleTimeout == TimeSpan.FromMinutes(10)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Restart_ConfigLogLevel_PassesStartOptions()
    {
        var server = NewServer();
        var config = Substitute.For<Foundry.Core.Config.IConfigResolver>();
        config.ResolveServerPortOverride(Arg.Any<int?>()).Returns((int?)null);
        config.ResolveIdleTimeout(Arg.Any<int?>()).Returns((TimeSpan?)null);
        config.ResolveCacheDirectory(Arg.Any<string?>()).Returns((string?)null);
        config.ResolveLogLevel(Arg.Any<string?>()).Returns("debug");

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            server,
            new[] { "server", "restart" },
            config: config);

        Assert.Equal(0, exit);
        await server.Received(1).RestartAsync(
            Arg.Is<DaemonSpawnOptions?>(o => o != null && o.LogLevel == "debug"),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Restart_IdleTimeoutZero_DisablesIdleTimeoutExplicitly()
    {
        var server = NewServer();

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "restart", "--idle-timeout", "0" });

        Assert.Equal(0, exit);
        await server.Received(1).RestartAsync(
            Arg.Is<DaemonSpawnOptions?>(o => o != null && o.IdleTimeout == null),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("70000")]
    [InlineData("-1")]
    public async Task Restart_InvalidPort_ExitsTwo_AndDoesNotTouchService(string port)
    {
        var server = NewServer();

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "restart", "--port", port });

        Assert.Equal(2, exit);
        await server.DidNotReceive().StopAsync(Arg.Any<CancellationToken>());
        await server.DidNotReceive().StartAsync(Arg.Any<DaemonSpawnOptions?>(), Arg.Any<CancellationToken>());
        await server.DidNotReceive().RestartAsync(Arg.Any<DaemonSpawnOptions?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Restart_LogLevelOption_IsNotAccepted()
    {
        var server = NewServer();

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "restart", "--log-level", "debug" });

        Assert.Equal(2, exit);
        await server.DidNotReceive().RestartAsync(Arg.Any<DaemonSpawnOptions?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Restart_JsonOutput_EmitsStartEnvelope()
    {
        var server = NewServer(urls: new[] { "http://127.0.0.1:6000" });

        var (exit, _, jsonWriter) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "--output", "json", "server", "restart", "--port", "6000" });

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.True(doc.RootElement.GetProperty("running").GetBoolean());
        Assert.Equal(6000, doc.RootElement.GetProperty("port").GetInt32());
        Assert.Equal("http://127.0.0.1:6000", doc.RootElement.GetProperty("webUrls")[0].GetString());
    }
}
