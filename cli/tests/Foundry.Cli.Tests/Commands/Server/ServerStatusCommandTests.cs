// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Cli.Commands.Server;
using Foundry.Core.Daemon;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using NSubstitute;

namespace Foundry.Cli.Tests.Commands.Server;

[Trait("Category", "Unit")]
[Collection(nameof(ServerEnvCollection))]
public class ServerStatusCommandTests
{
    private static IServerService NewServer(bool running, IReadOnlyList<string>? urls = null)
    {
        var server = Substitute.For<IServerService>();
        server.GetStatusAsync(Arg.Any<CancellationToken>())
            .Returns(new ServerStatus
            {
                State = running ? Foundry.Core.Errors.DaemonState.Ready : null,
                Running = running,
                Urls = urls ?? Array.Empty<string>(),
            });
        return server;
    }

    private static IServerService NewServerInState(Foundry.Core.Errors.DaemonState state, string? diagnostic = null)
    {
        var server = Substitute.For<IServerService>();
        server.GetStatusAsync(Arg.Any<CancellationToken>())
            .Returns(new ServerStatus
            {
                State = state,
                Running = state == Foundry.Core.Errors.DaemonState.Ready,
                Diagnostic = diagnostic,
            });
        return server;
    }

    private static DaemonDiscoveryInfo SampleDiscovery(DateTimeOffset startedAt)
        => new(
            ProcessId: 12345,
            WebUrls: new[] { "http://127.0.0.1:5273" },
            ProtocolVersion: 1,
            DaemonVersion: "0.1.0",
            PackageVersion: "0.1.0",
            SdkVersion: "0.7.0",
            StartedAt: startedAt,
            LogFile: "/tmp/foundry/logs/daemon-2025-01-01.log");

    [Fact]
    public async Task Status_NoDaemonNoDiscovery_PrintsNotRunning_ExitsZero()
    {
        using var home = new FoundryHomeScope();
        var server = NewServer(running: false);

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "status" });

        Assert.Equal(0, exit);
        Assert.Contains("not running", console.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Status_NoDaemonNoDiscovery_JsonMode_RunningFalse()
    {
        using var home = new FoundryHomeScope();
        var server = NewServer(running: false);

        var (exit, _, jsonWriter) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "--output", "json", "server", "status" });

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.False(doc.RootElement.GetProperty("running").GetBoolean());
        Assert.Equal("not_running", doc.RootElement.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Status_InitializingDaemon_TextMode_ShowsInitializingState()
    {
        using var home = new FoundryHomeScope();
        var server = NewServerInState(Foundry.Core.Errors.DaemonState.Initializing);

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "status" });

        Assert.Equal(0, exit);
        Assert.Contains("initializing", console.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Status_FailedDaemon_JsonMode_SurfacesDiagnostic()
    {
        using var home = new FoundryHomeScope();
        var server = NewServerInState(
            Foundry.Core.Errors.DaemonState.Failed,
            diagnostic: "EP download failed");

        var (exit, _, jsonWriter) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "--output", "json", "server", "status" });

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.False(doc.RootElement.GetProperty("running").GetBoolean());
        Assert.Equal("failed", doc.RootElement.GetProperty("state").GetString());
        Assert.Equal("EP download failed", doc.RootElement.GetProperty("diagnostic").GetString());
    }

    [Fact]
    public async Task Status_RunningDaemon_RendersAllFields()
    {
        using var home = new FoundryHomeScope();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        await DaemonDiscoveryFile.WriteAsync(
            Path.Combine(home.Home, DaemonPaths.DiscoveryFileName),
            SampleDiscovery(startedAt));

        var server = NewServer(running: true, urls: new[] { "http://127.0.0.1:5273" });

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "server", "status" });

        Assert.Equal(0, exit);
        var output = console.Output;
        Assert.Contains("12345", output);                       // pid
        Assert.Contains("http://127.0.0.1:5273", output);       // urls
        Assert.Contains("daemon-2025-01-01.log", output);       // log file
        // Wire-protocol / SDK / package versions are intentionally NOT
        // displayed in `server status` — they belong in a future
        // `foundry doctor` style diagnostic command.
        Assert.DoesNotContain("Protocol version", output);
        Assert.DoesNotContain("SDK version", output);
        Assert.DoesNotContain("Package version", output);
    }

    [Fact]
    public async Task Status_JsonMode_EmitsExpectedShape()
    {
        using var home = new FoundryHomeScope();
        var startedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        await DaemonDiscoveryFile.WriteAsync(
            Path.Combine(home.Home, DaemonPaths.DiscoveryFileName),
            SampleDiscovery(startedAt));

        var server = NewServer(running: true, urls: new[] { "http://127.0.0.1:5273" });

        var (exit, _, jsonWriter) = await ServerCommandTestHost.InvokeAsync(
            server, new[] { "--output", "json", "server", "status" });

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        var root = doc.RootElement;
        Assert.True(root.GetProperty("running").GetBoolean());
        Assert.Equal("ready", root.GetProperty("state").GetString());
        Assert.Equal(12345, root.GetProperty("pid").GetInt32());
        Assert.NotNull(root.GetProperty("uptime").GetString());
        Assert.NotNull(root.GetProperty("startedAt").GetString());
        Assert.Equal("http://127.0.0.1:5273", root.GetProperty("webUrls")[0].GetString());
        // Versions removed from the JSON envelope alongside the text view.
        Assert.False(root.TryGetProperty("protocolVersion", out _));
        Assert.False(root.TryGetProperty("sdkVersion", out _));
        Assert.False(root.TryGetProperty("daemonVersion", out _));
        Assert.False(root.TryGetProperty("packageVersion", out _));
    }

    [Theory]
    [InlineData("status", false, "http://127.0.0.1:55796")]
    [InlineData("status", true, "http://127.0.0.1:55796")]
    [InlineData("status", false, "http://127.0.0.1:55796/")]
    [InlineData("start", false, "http://127.0.0.1:55796")]
    public async Task ServerCommands_RunningWithBoundRoot_DisplayLabeledPublicAndLocalApiUrls(
        string command, bool discovery, string rootUrl)
    {
        using var home = new FoundryHomeScope();
        if (discovery)
        {
            await DaemonDiscoveryFile.WriteAsync(
                Path.Combine(home.Home, DaemonPaths.DiscoveryFileName),
                SampleDiscovery(DateTimeOffset.UtcNow.AddMinutes(-5)) with { WebUrls = [rootUrl] });
        }
        var server = NewServer(running: true, urls: [rootUrl]);
        server.StartAsync(Arg.Any<DaemonSpawnOptions?>(), Arg.Any<CancellationToken>())
            .Returns(new ServerStatus
            {
                State = Foundry.Core.Errors.DaemonState.Ready,
                Running = true,
                Urls = [rootUrl],
            });

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(
            server, ["server", command]);

        Assert.Equal(0, exit);
        Assert.Contains("Public Catalog API", console.Output);
        Assert.Contains(rootUrl.TrimEnd('/') + "/v1/", console.Output);
        Assert.Contains("Local Catalog (BYOM) API", console.Output);
        Assert.Contains(rootUrl.TrimEnd('/') + "/catalogs/local/v1/", console.Output);
    }

    [Theory]
    [InlineData(0, "0s")]
    [InlineData(1, "1s")]
    [InlineData(60, "1m 0s")]
    [InlineData(3600, "1h 0m 0s")]
    [InlineData(3661, "1h 1m 1s")]
    [InlineData(86400 * 2 + 3600 * 4 + 60 * 17 + 3, "2d 4h 17m 3s")]
    public void FormatUptime_KnownInputs(int seconds, string expected)
    {
        var actual = UptimeFormatter.Format(TimeSpan.FromSeconds(seconds));
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void FormatUptime_NegativeOrZero_ReturnsZeroSeconds()
    {
        Assert.Equal("0s", UptimeFormatter.Format(TimeSpan.FromSeconds(-5)));
        Assert.Equal("0s", UptimeFormatter.Format(TimeSpan.Zero));
    }
}
