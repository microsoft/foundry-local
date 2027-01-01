// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Cli.Commands.Models;
using Foundry.Cli.Sdk;
using Foundry.Core.Output;
using Foundry.Core.Platform;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Models;

[Trait("Category", "Unit")]
public sealed class ModelLoadCommandTests
{
    [Fact]
    public async Task Load_KnownAlias_AlreadyCached_OnlyCallsLoad()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true));

        var (exitCode, _, _) = await InvokeAsync(catalog, prompts: null,
            new[] { "model", "load", "phi-4-mini" });

        Assert.Equal(0, exitCode);
        // Cached → no download path entered.
        await catalog.DidNotReceive().DownloadAsync(
            Arg.Any<string>(), Arg.Any<IProgress<double>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await catalog.Received(1).LoadAsync("phi-4-mini-id", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Load_KnownAlias_NotCached_DownloadsThenLoads()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: false));

        var (exitCode, _, _) = await InvokeAsync(catalog, prompts: null,
            new[] { "model", "load", "phi-4-mini" });

        Assert.Equal(0, exitCode);
        Received.InOrder(() =>
        {
            catalog.DownloadAsync("phi-4-mini-id", Arg.Any<IProgress<double>>(), false, Arg.Any<CancellationToken>());
            catalog.LoadAsync("phi-4-mini-id", Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task Load_UnknownAlias_ExitsThree()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("missing", Arg.Any<CancellationToken>()).Returns((ModelDetail?)null);
        catalog.ListAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<ModelListItem>());

        var (exitCode, _, jsonWriter) = await InvokeAsync(catalog, prompts: null,
            new[] { "--output", "json", "model", "load", "missing" });

        Assert.Equal(3, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.Equal("MODEL_NOT_FOUND", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        await catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Load_NoArg_TextMode_LaunchesVariantPicker()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        // Mirrors `model download` — the load picker is variant-level so users
        // pick the exact device-optimised build they want loaded.
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(new[]
        {
            VariantRow("alpha", "alpha-cuda-gpu", DeviceKind.Gpu, cached: true),
            VariantRow("beta", "beta-cpu", DeviceKind.Cpu, cached: false),
            VariantRow("beta", "beta-gpu", DeviceKind.Gpu, cached: false),
        });
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<ModelListItem>());
        catalog.GetAsync("alpha-cuda-gpu", Arg.Any<CancellationToken>())
            .Returns(Detail("alpha", cached: true, id: "alpha-cuda-gpu"));

        // Picker order: Loaded → Cached → Available, ties broken by alias.
        // Nothing loaded → cached "alpha-cuda-gpu" wins index 0.
        var prompts = new RecordingPromptService(answer: 0);
        var (exitCode, _, _) = await InvokeAsync(catalog, prompts, new[] { "model", "load" });

        Assert.Equal(0, exitCode);
        var variantIds = prompts.LastChoices!.Cast<ModelCommandTree.VariantPickerEntry>()
            .Select(e => e.Row.VariantId).ToArray();
        Assert.Equal(new[] { "alpha-cuda-gpu", "beta-cpu", "beta-gpu" }, variantIds);
        await catalog.Received(1).LoadAsync("alpha-cuda-gpu", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Load_NoArg_JsonMode_ExitsTwoWithoutSideEffects()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        var (exitCode, _, jsonWriter) = await InvokeAsync(catalog, prompts: null,
            new[] { "--output", "json", "model", "load" });

        Assert.Equal(2, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.Equal("INVALID_ARGUMENT", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        await catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().DownloadAsync(
            Arg.Any<string>(), Arg.Any<IProgress<double>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Load_JsonMode_KnownAlias_EmitsSuccessEnvelope()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true));

        var (exitCode, _, jsonWriter) = await InvokeAsync(catalog, prompts: null,
            new[] { "--output", "json", "model", "load", "phi-4-mini" });

        Assert.Equal(0, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        await catalog.Received(1).LoadAsync("phi-4-mini-id", Arg.Any<CancellationToken>());
    }

    private static ModelDetail Detail(string alias, bool cached, string? id = null) => new()
    {
        Alias = alias,
        Id = id ?? alias + "-id",
        DisplayName = alias.ToUpperInvariant(),
        Type = ModelType.Chat,
        Device = DeviceKind.Gpu,
        FileSizeMb = 2048,
        Cached = cached,
        Variants = Array.Empty<ModelVariantInfo>(),
    };

    private static ModelVariantRow VariantRow(string alias, string variantId, DeviceKind device, bool cached) => new()
    {
        Alias = alias,
        VariantName = variantId,
        VariantId = variantId,
        Type = ModelType.Chat,
        Device = device,
        ExecutionProvider = device + "ExecutionProvider",
        FileSizeMb = 1024,
        Cached = cached,
    };

    internal static async Task<(int ExitCode, TestConsole Console, StringWriter JsonWriter)> InvokeAsync(
        IModelCatalogService catalog,
        IPromptService? prompts,
        string[] args)
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Capabilities.ColorSystem = ColorSystem.TrueColor;
        console.Profile.Width = 200;
        var jsonWriter = new StringWriter();

        var noise = Substitute.For<INoiseSuppressor>();
        noise.SuppressNativeOutput(Arg.Any<NoiseSuppressionLayers>()).Returns(Substitute.For<IDisposable>());

        Func<OutputMode, ServiceProvider> factory = mode =>
        {
            var services = new ServiceCollection();
            services.AddSingleton(catalog);
            services.AddSingleton<IPromptService>(prompts ?? new TestPromptService());
            services.AddSingleton<INoiseSuppressor>(noise);
            if (mode == OutputMode.Json)
            {
                services.AddSingleton<IOutputRenderer>(_ => new Foundry.Core.Output.JsonRenderer(jsonWriter));
                services.AddSingleton<IModelDownloadProgressReporter>(_ => new TestNullModelDownloadProgressReporter());
            }
            else
            {
                services.AddSingleton<IOutputRenderer>(_ => new Foundry.Cli.Output.TextRenderer(console, jsonWriter));
                services.AddSingleton<IModelDownloadProgressReporter>(sp =>
                    new SpectreModelDownloadProgressReporter(console, sp.GetRequiredService<INoiseSuppressor>()));
            }
            return services.BuildServiceProvider();
        };

        var exitCode = await Foundry.Cli.Program.InvokeAsync(
            args,
            errorWriter: jsonWriter,
            rootCommand: Foundry.Cli.Program.BuildRootCommand(factory));
        return (exitCode, console, jsonWriter);
    }

    /// <summary>Test-double reporter that simply runs the download with a sink progress.</summary>
    internal sealed class TestNullModelDownloadProgressReporter : IModelDownloadProgressReporter
    {
        public Task TrackAsync(string label, long? totalBytes, Func<IProgress<double>, Task> download, CancellationToken cancellationToken = default)
            => download(new Progress<double>());
    }

    /// <summary>Captures the choices passed to <see cref="IPromptService.SelectAsync{T}"/>.</summary>
    internal sealed class RecordingPromptService : IPromptService
    {
        private readonly int _answerIndex;
        public System.Collections.IEnumerable? LastChoices { get; private set; }

        public RecordingPromptService(int answer) => _answerIndex = answer;

        public Task<T> SelectAsync<T>(string title, IEnumerable<T> choices, CancellationToken cancellationToken = default)
            where T : notnull
        {
            var materialized = choices.ToArray();
            LastChoices = materialized;
            return Task.FromResult(materialized[_answerIndex]);
        }

        public Task<bool> ConfirmAsync(string question, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string> TextInputAsync(string prompt, string? placeholder = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
