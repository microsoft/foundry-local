// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using NSubstitute;

namespace Foundry.Cli.Tests.Commands.Server;

[Trait("Category", "Unit")]
public class ServerStartCommandTests
{
    private static IServerService NewServer(IReadOnlyList<string>? urls = null, bool alreadyRunning = false)
    {
        var server = Substitute.For<IServerService>();
        var resolvedUrls = urls ?? new[] { "http://127.0.0.1:5273" };
        // ServerStartCommand pre-checks via GetStatusAsync to decide between
        // the "Server started." (fresh spawn) and "Server is already
        // running." copy paths. Default fixture: no daemon present so the
        // "fresh spawn" banner copy is exercised.
        server.GetStatusAsync(Arg.Any<CancellationToken>())
            .Returns(new ServerStatus
            {
                State = alreadyRunning ? Foundry.Core.Errors.DaemonState.Ready : null,
                Running = alreadyRunning,
                Urls = alreadyRunning ? resolvedUrls : Array.Empty<string>(),
            });
        server.StartAsync(Arg.Any<DaemonSpawnOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new ServerStatus
            {
                State = Foundry.Core.Errors.DaemonState.Ready,
                Running = true,
                Urls = resolvedUrls,
            });
        return server;
    }

    [Fact]
    public async Task Start_NoArgs_DoesNotPassSpawnOptions()
    {
        var server = NewServer();

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(server, new[] { "server", "start" });

        Assert.Equal(0, exit);
        await server.Received(1).StartAsync(
            Arg.Is<DaemonSpawnOptions?>(o => o == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Start_NoArgs_WithConfigResolver_PassesDefaultLogLevel()
    {
        var server = NewServer();
        var config = Substitute.For<Foundry.Core.Config.IConfigResolver>();
        config.ResolveServerPortOverride(Arg.Any<int?>()).Returns((int?)null);
        config.ResolveIdleTimeout(Arg.Any<int?>()).Returns((TimeSpan?)null);
        config.ResolveCacheDirectory(Arg.Any<string?>()).Returns((string?)null);
        config.ResolveLogLevel(Arg.Any<string?>()).Returns(Foundry.Core.Config.FoundryConfig.DefaultLogLevel);

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            server,
            new[] { "server", "start" },
            config: config);

        Assert.Equal(0, exit);
        await server.Received(1).StartAsync(
            Arg.Is<DaemonSpawnOptions?>(o => o != null && o.LogLevel == Foundry.Core.Config.FoundryConfig.DefaultLogLevel),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Start_WithPort_PassesSpawnOptions()
    {
        var server = NewServer();

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "start", "--port", "6000" });

        Assert.Equal(0, exit);
        await server.Received(1).StartAsync(
            Arg.Is<DaemonSpawnOptions?>(o => o != null && o.Port == 6000 && o.IdleTimeout == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Start_WithIdleTimeout_PassesSpawnOptions()
    {
        var server = NewServer();

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "start", "--idle-timeout", "10" });

        Assert.Equal(0, exit);
        await server.Received(1).StartAsync(
            Arg.Is<DaemonSpawnOptions?>(o => o != null && o.IdleTimeout == TimeSpan.FromMinutes(10)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Start_ConfigLogLevel_PassesSpawnOptions()
    {
        var server = NewServer();
        var config = Substitute.For<Foundry.Core.Config.IConfigResolver>();
        config.ResolveServerPortOverride(Arg.Any<int?>()).Returns((int?)null);
        config.ResolveIdleTimeout(Arg.Any<int?>()).Returns((TimeSpan?)null);
        config.ResolveCacheDirectory(Arg.Any<string?>()).Returns((string?)null);
        config.ResolveLogLevel(Arg.Any<string?>()).Returns("debug");

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            server,
            new[] { "server", "start" },
            config: config);

        Assert.Equal(0, exit);
        await server.Received(1).StartAsync(
            Arg.Is<DaemonSpawnOptions?>(o => o != null && o.LogLevel == "debug"),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("70000")]
    [InlineData("-1")]
    public async Task Start_InvalidPort_ExitsTwo(string port)
    {
        var server = NewServer();

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "start", "--port", port });

        Assert.Equal(2, exit);
        await server.DidNotReceive().StartAsync(Arg.Any<DaemonSpawnOptions?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Start_PortZero_IsAcceptedAsExplicitEphemeral()
    {
        // Port 0 is the SDK / kernel "pick an ephemeral port" sentinel — same
        // behaviour as omitting --port, but explicit. Reject would surprise
        // any user who's familiar with the convention from Kestrel, sockets,
        // etc.
        var server = NewServer();

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "start", "--port", "0" });

        Assert.Equal(0, exit);
        await server.Received(1).StartAsync(
            Arg.Is<DaemonSpawnOptions?>(o => o != null && o.Port == 0),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("-1")]
    [InlineData("-100")]
    public async Task Start_InvalidIdleTimeout_ExitsTwo(string minutes)
    {
        var server = NewServer();

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "start", "--idle-timeout", minutes });

        Assert.Equal(2, exit);
    }

    [Fact]
    public async Task Start_LogLevelOption_IsNotAccepted()
    {
        var server = NewServer();

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "start", "--log-level", "debug" });

        Assert.Equal(2, exit);
        await server.DidNotReceive().StartAsync(Arg.Any<DaemonSpawnOptions?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Start_IdleTimeoutZero_DisablesIdleTimeoutExplicitly()
    {
        // --idle-timeout 0 is the documented "disable" sentinel — must reach
        // the daemon as a non-null spawn options block with IdleTimeout=null
        // so IpcServerService doesn't fall back to the resolver default and
        // silently re-enable the timeout.
        var server = NewServer();

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "start", "--idle-timeout", "0" });

        Assert.Equal(0, exit);
        await server.Received(1).StartAsync(
            Arg.Is<DaemonSpawnOptions?>(o => o != null && o.IdleTimeout == null),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Start_AlreadyRunning_RendersUrls()
    {
        // The URL block is only the command's responsibility on the
        // already-running path. On the spawn path, the
        // DaemonStartupProgressReporterAdapter renders "Server ready (URL)"
        // — that adapter isn't wired in this test harness, so testing
        // URLs through the spawn path here would always be empty.
        var server = NewServer(
            urls: new[] { "http://127.0.0.1:5273", "http://localhost:5273" },
            alreadyRunning: true);

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(server, new[] { "server", "start" });

        Assert.Equal(0, exit);
        Assert.Contains("http://127.0.0.1:5273", console.Output);
        Assert.Contains("http://localhost:5273", console.Output);
    }

    [Fact]
    public async Task Start_AlreadyRunning_RendersAlreadyRunningCopy_NoSpawnDisclaimer()
    {
        var server = NewServer(
            urls: new[] { "http://127.0.0.1:5273" },
            alreadyRunning: true);
        var config = Substitute.For<Foundry.Core.Config.IConfigResolver>();
        config.ResolveServerPortOverride(Arg.Any<int?>()).Returns((int?)null);
        config.ResolveIdleTimeout(Arg.Any<int?>()).Returns((TimeSpan?)null);
        config.ResolveCacheDirectory(Arg.Any<string?>()).Returns((string?)null);
        config.ResolveLogLevel(Arg.Any<string?>()).Returns(Foundry.Core.Config.FoundryConfig.DefaultLogLevel);

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(
            server,
            new[] { "server", "start" },
            config: config);

        Assert.Equal(0, exit);
        Assert.Contains("already running", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Server started", console.Output);
        // No --port/--idle-timeout were passed → no disclaimer either.
        Assert.DoesNotContain("ignored", console.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Start_AlreadyRunning_WithIgnoredArgs_RendersDisclaimer()
    {
        var server = NewServer(
            urls: new[] { "http://127.0.0.1:5273" },
            alreadyRunning: true);

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "start", "--port", "6000" });

        Assert.Equal(0, exit);
        Assert.Contains("already running", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("ignored", console.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Start_FreshSpawn_DoesNotRenderIgnoredDisclaimer()
    {
        // Common case: --port supplied, daemon NOT already running. The
        // disclaimer would be wrong — the args were honoured. Regression
        // test for the previous bug where the disclaimer always fired.
        var server = NewServer();

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "start", "--port", "6000" });

        Assert.Equal(0, exit);
        Assert.DoesNotContain("ignored", console.Output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("already running", console.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Start_JsonOutput_IncludesUrlsAndPort()
    {
        var server = NewServer(urls: new[] { "http://127.0.0.1:6000" });

        var (exit, _, jsonWriter) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "--output", "json", "server", "start", "--port", "6000" });

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.True(doc.RootElement.GetProperty("running").GetBoolean());
        Assert.Equal(6000, doc.RootElement.GetProperty("port").GetInt32());
        var urls = doc.RootElement.GetProperty("webUrls");
        Assert.Equal("http://127.0.0.1:6000", urls[0].GetString());
    }

    [Fact]
    public async Task Start_JsonOutput_WhenAlreadyRunning_ReportsActualPort()
    {
        var server = NewServer(urls: new[] { "http://127.0.0.1:5273" }, alreadyRunning: true);

        var (exit, _, jsonWriter) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "--output", "json", "server", "start", "--port", "6000", "--idle-timeout", "10" });

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.Equal(5273, doc.RootElement.GetProperty("port").GetInt32());
        Assert.Equal("http://127.0.0.1:5273", doc.RootElement.GetProperty("webUrls")[0].GetString());
        Assert.False(doc.RootElement.TryGetProperty("idleTimeoutMinutes", out _));
    }

    [Theory]
    [InlineData(Foundry.Core.Errors.DaemonState.Bootstrap)]
    [InlineData(Foundry.Core.Errors.DaemonState.Initializing)]
    [InlineData(Foundry.Core.Errors.DaemonState.Failed)]
    public async Task Start_NonReadyState_DoesNotRenderAlreadyRunning(Foundry.Core.Errors.DaemonState state)
    {
        // A daemon in Bootstrap/Initializing/Failed is NOT considered "already
        // running" — the pre-check must use Running (== Ready), not State != null.
        var server = Substitute.For<IServerService>();
        server.GetStatusAsync(Arg.Any<CancellationToken>())
            .Returns(new ServerStatus { State = state, Running = false });
        server.StartAsync(Arg.Any<DaemonSpawnOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new ServerStatus
            {
                State = Foundry.Core.Errors.DaemonState.Ready,
                Running = true,
                Urls = new[] { "http://127.0.0.1:5273" },
            });

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(server, new[] { "server", "start" });

        Assert.Equal(0, exit);
        Assert.DoesNotContain("already running", console.Output, StringComparison.OrdinalIgnoreCase);
    }
}
