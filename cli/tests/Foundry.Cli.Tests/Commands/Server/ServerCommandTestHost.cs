// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Foundry.Cli.Output;
using Foundry.Cli.Sdk;
using Foundry.Core.Config;
using Foundry.Core.Daemon;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Platform;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.Cli.Prompts;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Server;

/// <summary>
/// Per-test isolation of the state and configuration homes for status/logs
/// commands that touch <c>~/.foundry</c>.
/// </summary>
internal sealed class FoundryHomeScope : IDisposable
{
    public string Home { get; }
    public string ConfigHome { get; }
    private readonly string? _previous;
    private readonly string? _previousConfigHome;
    public FoundryHomeScope(bool separateConfigHome = false)
    {
        Home = Path.Combine(AppContext.BaseDirectory, "foundry-test-" + Guid.NewGuid().ToString("N"));
        ConfigHome = separateConfigHome ? Path.Combine(Home, "config-home") : Home;
        Directory.CreateDirectory(Home);
        _previous = Environment.GetEnvironmentVariable(DaemonPaths.HomeEnvironmentVariable);
        _previousConfigHome = Environment.GetEnvironmentVariable(EnvironmentVariables.Home);
        Environment.SetEnvironmentVariable(DaemonPaths.HomeEnvironmentVariable, Home);
        Environment.SetEnvironmentVariable(EnvironmentVariables.Home, ConfigHome);
    }
    public void Dispose()
    {
        Environment.SetEnvironmentVariable(DaemonPaths.HomeEnvironmentVariable, _previous);
        Environment.SetEnvironmentVariable(EnvironmentVariables.Home, _previousConfigHome);
        try { Directory.Delete(Home, recursive: true); } catch { /* best effort */ }
    }
}

/// <summary>
/// Lightweight test harness that builds the production root command against
/// an injected <see cref="IServerService"/>.
/// </summary>
internal static class ServerCommandTestHost
{
    public static async Task<(int ExitCode, TestConsole Console, StringWriter JsonWriter)> InvokeAsync(
        IServerService server,
        string[] args,
        Foundry.Cli.Commands.Server.ILogTailer? tailer = null,
        IConfigResolver? config = null,
        CancellationToken cancellationToken = default)
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = false;
        console.Profile.Width = 200;
        var jsonWriter = new StringWriter();

        var noise = Substitute.For<INoiseSuppressor>();
        noise.SuppressNativeOutput(Arg.Any<NoiseSuppressionLayers>()).Returns(Substitute.For<IDisposable>());

        Func<OutputMode, ServiceProvider> factory = mode =>
        {
            var services = new ServiceCollection();
            services.AddSingleton(server);
            services.AddSingleton<IPromptService>(new TestPromptService());
            services.AddSingleton<INoiseSuppressor>(noise);
            services.AddSingleton<IAnsiConsole>(console);
            if (config is not null)
            {
                services.AddSingleton<IConfigResolver>(config);
            }
            if (tailer is not null)
            {
                services.AddSingleton(tailer);
            }
            if (mode == OutputMode.Json)
            {
                services.AddSingleton<IOutputRenderer>(_ => new JsonRenderer(jsonWriter));
            }
            else
            {
                services.AddSingleton<IOutputRenderer>(_ => new TextRenderer(console, jsonWriter));
            }
            return services.BuildServiceProvider();
        };

        var exitCode = await Foundry.Cli.Program.InvokeAsync(
            args,
            errorWriter: jsonWriter,
            rootCommand: Foundry.Cli.Program.BuildRootCommand(factory),
            cancellationToken: cancellationToken);
        return (exitCode, console, jsonWriter);
    }
}
