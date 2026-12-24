// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Cli.Output;
using Foundry.Core.Config;
using Foundry.Core.Output;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Config;

public sealed class ConfigCommandTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "foundry-config-cmd-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
        catch { }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfigShow_Text_RendersDefaults()
    {
        var (exit, console, _, _) = await InvokeAsync(["config", "show"]);

        Assert.Equal(0, exit);
        Assert.Contains("port", console.Output);
        Assert.Contains("cache-directory", console.Output);
        Assert.Contains("log-level", console.Output);
        Assert.Contains("info", console.Output);
        Assert.Contains("default", console.Output);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfigShow_Json_RendersSettingsArray()
    {
        var (exit, _, writer, _) = await InvokeAsync(["--output", "json", "config", "show"]);

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(writer.ToString());
        Assert.True(doc.RootElement.GetProperty("settings").GetArrayLength() >= 4);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfigSet_InvalidKey_ReturnsExitCodeTwo()
    {
        var (exit, _, _, _) = await InvokeAsync(["config", "set", "bogus", "x"]);

        Assert.Equal(2, exit);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfigSet_CacheDirectory_Force_StopsServerAndPersists()
    {
        var cache = Path.Combine(_tempDir, "models");
        Directory.CreateDirectory(cache);
        var server = Substitute.For<IServerService>();

        var (exit, _, _, config) = await InvokeAsync(["config", "set", "cache-directory", cache, "--force"], server);

        Assert.Equal(0, exit);
        Assert.Equal(Path.GetFullPath(cache), config.Load().CacheDirectory);
        await server.Received(1).StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfigReset_Force_ClearsAllValues()
    {
        var (exit, _, _, config) = await InvokeAsync(["config", "set", "port", "5500", "--force"]);
        Assert.Equal(0, exit);

        (exit, _, _, config) = await InvokeAsync(["config", "reset", "--force"], config: config);

        Assert.Equal(0, exit);
        Assert.Null(config.Load().ServerPort);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfigReset_JsonWithoutKeyOrForce_PreservesConfig()
    {
        var server = Substitute.For<IServerService>();
        var (_, _, _, config) = await InvokeAsync(["config", "set", "port", "5500", "--force"]);

        var (exit, _, _, _) = await InvokeAsync(["--output", "json", "config", "reset"], server, config);

        Assert.Equal(2, exit);
        Assert.Equal(5500, config.Load().ServerPort);
        await server.DidNotReceive().StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfigReset_CacheDirectory_Force_StopsServer()
    {
        var cache = Path.Combine(_tempDir, "models");
        Directory.CreateDirectory(cache);
        var server = Substitute.For<IServerService>();
        var (_, _, _, config) = await InvokeAsync(["config", "set", "cache-directory", cache, "--force"], server);

        var (exit, _, _, _) = await InvokeAsync(["config", "reset", "cache-directory", "--force"], server, config);

        Assert.Equal(0, exit);
        Assert.Null(config.Load().CacheDirectory);
        await server.Received(2).StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfigReset_CacheDirectory_WhenUnset_DoesNotStopServer()
    {
        var server = Substitute.For<IServerService>();

        var (exit, _, _, config) = await InvokeAsync(["config", "reset", "cache-directory", "--force"], server);

        Assert.Equal(0, exit);
        Assert.Null(config.Load().CacheDirectory);
        await server.DidNotReceive().StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfigSet_Port_Force_StopsServerWhenValueChanges()
    {
        var server = Substitute.For<IServerService>();

        var (exit, _, _, config) = await InvokeAsync(["config", "set", "port", "5274", "--force"], server);

        Assert.Equal(0, exit);
        Assert.Equal(5274, config.Load().ServerPort);
        await server.Received(1).StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfigSet_LogLevel_Force_NormalizesAndStopsServerWhenValueChanges()
    {
        var server = Substitute.For<IServerService>();

        var (exit, _, _, config) = await InvokeAsync(["config", "set", "log-level", "DEBUG", "--force"], server);

        Assert.Equal(0, exit);
        Assert.Equal("debug", config.Load().LogLevel);
        await server.Received(1).StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfigReset_LogLevel_Force_StopsServer()
    {
        var server = Substitute.For<IServerService>();
        var (_, _, _, config) = await InvokeAsync(["config", "set", "log-level", "debug", "--force"], server);

        var (exit, _, _, _) = await InvokeAsync(["config", "reset", "log-level", "--force"], server, config);

        Assert.Equal(0, exit);
        Assert.Null(config.Load().LogLevel);
        await server.Received(2).StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfigSet_Port_Invalid_DoesNotStopServer()
    {
        var server = Substitute.For<IServerService>();

        var (exit, _, _, _) = await InvokeAsync(["config", "set", "port", "99999", "--force"], server);

        Assert.Equal(2, exit);
        await server.DidNotReceive().StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConfigSet_IdleTimeout_NoOp_DoesNotStopServer()
    {
        var server = Substitute.For<IServerService>();
        var config = new ConfigService(new TestPathProvider(_tempDir));
        config.Set(ConfigKeys.IdleTimeoutMinutes, "15");

        var (exit, _, _, _) = await InvokeAsync(["config", "set", "idle-timeout-minutes", "15", "--force"], server, config);

        Assert.Equal(0, exit);
        await server.DidNotReceive().StopAsync(Arg.Any<CancellationToken>());
    }

    private async Task<(int ExitCode, TestConsole Console, StringWriter Writer, IConfigService Config)> InvokeAsync(
        string[] args,
        IServerService? server = null,
        IConfigService? config = null)
    {
        Directory.CreateDirectory(_tempDir);
        var paths = new TestPathProvider(_tempDir);
        config ??= new ConfigService(paths);
        server ??= Substitute.For<IServerService>();
        var prompts = new TestPromptService();
        var console = new TestConsole();
        console.Profile.Width = 200;
        var writer = new StringWriter();

        Func<OutputMode, ServiceProvider> factory = mode =>
        {
            var services = new ServiceCollection();
            services.AddSingleton(server);
            services.AddSingleton<IConfigPathProvider>(paths);
            services.AddSingleton(config);
            services.AddSingleton<IPromptService>(prompts);
            services.AddSingleton<IOutputRenderer>(_ => mode == OutputMode.Json
                ? new JsonRenderer(writer)
                : new TextRenderer(console, writer));
            return services.BuildServiceProvider();
        };

        var exit = await Program.InvokeAsync(args, writer, Program.BuildRootCommand(factory));
        return (exit, console, writer, config);
    }

    private sealed class TestPathProvider : IConfigPathProvider
    {
        public TestPathProvider(string dir)
        {
            ConfigDirectory = dir;
            ConfigFilePath = Path.Combine(dir, "config.json");
        }
        public string ConfigDirectory { get; }
        public string ConfigFilePath { get; }
    }
}
