// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.RegularExpressions;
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
public sealed class ModelDownloadCommandTests
{
    private static readonly Regex AnsiRegex = new(@"\x1B\[[0-?]*[ -/]*[@-~]", RegexOptions.Compiled);

    [Fact]
    public async Task Download_KnownAlias_InvokesDownloadAndExitsZero()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>()).Returns(Detail("phi-4-mini", cached: false));

        var (exitCode, console, _) = await InvokeAsync(catalog, prompts: null,
            new[] { "model", "download", "phi-4-mini" });

        Assert.Equal(0, exitCode);
        // The command targets the resolved variant id (detail.Id) — gives the
        // user deterministic behaviour regardless of whether they pass an
        // alias or a variant id. The test fixture's Detail uses Id = alias + "-id".
        await catalog.Received(1).DownloadAsync("phi-4-mini-id", Arg.Any<IProgress<double>>(), false, Arg.Any<CancellationToken>());
        var plain = AnsiRegex.Replace(console.Output, string.Empty);
        Assert.Contains("phi-4-mini", plain);
    }

    [Fact]
    public async Task Download_AlreadyCached_SkipsDownload()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>()).Returns(Detail("phi-4-mini", cached: true));

        var (exitCode, console, _) = await InvokeAsync(catalog, prompts: null,
            new[] { "model", "download", "phi-4-mini" });

        Assert.Equal(0, exitCode);
        await catalog.DidNotReceive().DownloadAsync(Arg.Any<string>(), Arg.Any<IProgress<double>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        var plain = AnsiRegex.Replace(console.Output, string.Empty);
        Assert.Contains("already", plain, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Download_CachedLocal_RejectsWithoutDownload(bool force, bool json)
    {
        const string modelId = "local-model-cpu:7";
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("local-model", Arg.Any<CancellationToken>())
            .Returns(Detail("local-model", cached: true, id: modelId, source: "Local"));
        var args = new List<string> { "model", "download", "local-model" };
        if (force)
        {
            args.Add("--force");
        }
        if (json)
        {
            args.InsertRange(0, new[] { "--output", "json" });
        }

        var (exitCode, console, errorWriter) = await InvokeAsync(catalog, prompts: null, args.ToArray());

        await catalog.DidNotReceive().DownloadAsync(
            Arg.Any<string>(), Arg.Any<IProgress<double>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        Assert.Equal(2, exitCode);
        var output = Regex.Replace(AnsiRegex.Replace(console.Output + errorWriter.ToString(), string.Empty), @"\s+", " ");
        Assert.DoesNotContain("--force", output);
        Assert.DoesNotContain("already cached", output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain($"Downloaded '{modelId}'", output, StringComparison.OrdinalIgnoreCase);
        if (json)
        {
            using var doc = JsonDocument.Parse(errorWriter.ToString().Trim());
            var error = doc.RootElement.GetProperty("error");
            Assert.Equal("INVALID_ARGUMENT", error.GetProperty("code").GetString());
            output = error.GetProperty("hint").GetString()!;
        }
        Assert.Contains($"foundry model unregister \"{modelId}\"", output);
        Assert.Contains("does not delete the model folder", output);
    }

    [Fact]
    public async Task Download_AlreadyCached_WithForce_PassesForceThroughToService()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>()).Returns(Detail("phi-4-mini", cached: true));

        var (exitCode, _, _) = await InvokeAsync(catalog, prompts: null,
            new[] { "model", "download", "phi-4-mini", "--force" });

        Assert.Equal(0, exitCode);
        // --force is delegated to DownloadAsync(force: true) which handles
        // eviction + re-download on the same resolved IModel instance.
        await catalog.Received(1).DownloadAsync(
            "phi-4-mini-id",
            Arg.Any<IProgress<double>>(),
            true,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Download_Force_OnUncachedModel_StillPassesForceFlag()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>()).Returns(Detail("phi-4-mini", cached: false));

        var (exitCode, _, _) = await InvokeAsync(catalog, prompts: null,
            new[] { "model", "download", "phi-4-mini", "--force" });

        Assert.Equal(0, exitCode);
        await catalog.Received(1).DownloadAsync(
            "phi-4-mini-id",
            Arg.Any<IProgress<double>>(),
            true,
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Download_UnknownAlias_ExitsThreeWithoutCrash()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("missing", Arg.Any<CancellationToken>()).Returns((ModelDetail?)null);

        var (exitCode, _, jsonWriter) = await InvokeAsync(catalog, prompts: null,
            new[] { "--output", "json", "model", "download", "missing" });

        Assert.Equal(3, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.Equal("MODEL_NOT_FOUND", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        await catalog.DidNotReceive().DownloadAsync(Arg.Any<string>(), Arg.Any<IProgress<double>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Download_VariantId_Resolves_Through_Catalog_GetAsync()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        // SDK's GetModelVariantAsync returns a ModelVariant with Id = the
        // variant id; mirror that in the fixture so the assertion below
        // exercises the real "forward detail.Id verbatim" semantics.
        catalog.GetAsync("phi-4-mini-cuda-gpu", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: false, id: "phi-4-mini-cuda-gpu"));

        var (exitCode, _, _) = await InvokeAsync(catalog, prompts: null,
            new[] { "model", "download", "phi-4-mini-cuda-gpu" });

        Assert.Equal(0, exitCode);

        // detail.Id is the variant id — exactly what the user asked for.
        await catalog.Received(1).DownloadAsync("phi-4-mini-cuda-gpu", Arg.Any<IProgress<double>>(), false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Download_NoArg_TextMode_LaunchesPickerWithAllVariants()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(new[]
        {
            VariantRow("alpha", "alpha-cuda-gpu", DeviceKind.Gpu, cached: true),
            VariantRow("beta", "beta-cpu", DeviceKind.Cpu, cached: false),
            VariantRow("beta", "beta-gpu", DeviceKind.Gpu, cached: false),
        });
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<ModelListItem>());
        catalog.GetAsync("alpha-cuda-gpu", Arg.Any<CancellationToken>()).Returns(Detail("alpha", cached: true));

        // Picker order: Loaded → Cached → Available; ties broken by alias.
        // With nothing loaded, the cached "alpha-cuda-gpu" comes first.
        var prompts = new RecordingPromptService(answer: 0);
        var (exitCode, _, _) = await InvokeAsync(catalog, prompts, new[] { "model", "download" });

        Assert.Equal(0, exitCode);
        var variantIds = prompts.LastChoices!.Cast<ModelCommandTree.VariantPickerEntry>()
            .Select(e => e.Row.VariantId).ToArray();
        Assert.Equal(new[] { "alpha-cuda-gpu", "beta-cpu", "beta-gpu" }, variantIds);
        // Picked variant was already cached; no download triggered without --force.
        await catalog.DidNotReceive().DownloadAsync(Arg.Any<string>(), Arg.Any<IProgress<double>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Download_NoArg_TextMode_TolerantToListLoadedFailure()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(new[]
        {
            VariantRow("alpha", "alpha-cpu", DeviceKind.Cpu, cached: false),
        });
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>())
            .Returns<Task<IReadOnlyList<ModelListItem>>>(_ => throw new InvalidOperationException("daemon not running"));
        catalog.GetAsync("alpha-cpu", Arg.Any<CancellationToken>()).Returns(Detail("alpha", cached: false, id: "alpha-cpu"));

        var prompts = new RecordingPromptService(answer: 0);
        var (exitCode, _, _) = await InvokeAsync(catalog, prompts, new[] { "model", "download" });

        Assert.Equal(0, exitCode);
        await catalog.Received(1).DownloadAsync("alpha-cpu", Arg.Any<IProgress<double>>(), false, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Download_NoArg_JsonMode_ExitsTwoWithoutPrompt()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        var (exitCode, _, jsonWriter) = await InvokeAsync(catalog, prompts: null,
            new[] { "--output", "json", "model", "download" });

        Assert.Equal(2, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.Equal("INVALID_ARGUMENT", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        await catalog.DidNotReceive().DownloadAsync(Arg.Any<string>(), Arg.Any<IProgress<double>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Download_NoArg_EmptyCatalog_ExitsWithError()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(Array.Empty<ModelVariantRow>());

        // JSON-mode no-arg bails with INVALID_ARGUMENT before the picker runs.
        var (exitCode, _, jsonWriter) = await InvokeAsync(catalog, prompts: new TestPromptService(),
            new[] { "--output", "json", "model", "download" });

        Assert.Equal(2, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.Equal("INVALID_ARGUMENT", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task Download_NoArg_TextMode_EmptyCatalog_ThrowsModelNotFound()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(Array.Empty<ModelVariantRow>());

        // Text mode with prompt service → reaches PickVariantToDownloadAsync
        // which throws FoundryException(ModelNotFound) for an empty catalog.
        // Error renderer writes to the errorWriter (third tuple element).
        var (exitCode, _, errorWriter) = await InvokeAsync(catalog, prompts: new TestPromptService(),
            new[] { "model", "download" });

        Assert.Equal(3, exitCode);
        var errorOutput = errorWriter.ToString();
        Assert.Contains("No models", errorOutput, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Download_JsonMode_KnownAlias_EmitsSuccessEnvelope()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>()).Returns(Detail("phi-4-mini", cached: false));

        var (exitCode, _, jsonWriter) = await InvokeAsync(catalog, prompts: null,
            new[] { "--output", "json", "model", "download", "phi-4-mini" });

        Assert.Equal(0, exitCode);
        await catalog.Received(1).DownloadAsync("phi-4-mini-id", Arg.Any<IProgress<double>>(), false, Arg.Any<CancellationToken>());
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
    }

    private static ModelDetail Detail(string alias, bool cached, string? id = null, string source = "Public") => new()
    {
        Alias = alias,
        Id = id ?? alias + "-id",
        Source = source,
        DisplayName = alias.ToUpperInvariant(),
        Type = ModelType.Chat,
        Device = DeviceKind.Gpu,
        FileSizeMb = 2048,
        Cached = cached,
        Variants = Array.Empty<ModelVariantInfo>(),
    };

    private static ModelListItem ListItem(string alias, bool cached) => new()
    {
        Alias = alias,
        Id = alias + "-id",
        DisplayName = alias,
        Type = ModelType.Chat,
        Device = DeviceKind.Gpu,
        Cached = cached,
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

    private static async Task<(int ExitCode, TestConsole Console, StringWriter JsonWriter)> InvokeAsync(
        IModelCatalogService catalog,
        IPromptService? prompts,
        string[] args)
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Capabilities.ColorSystem = ColorSystem.TrueColor;
        console.Profile.Width = 200;
        var jsonWriter = new StringWriter();

        // Stub noise suppressor so the Spectre reporter can run in tests
        // without touching the real platform layer.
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
    private sealed class TestNullModelDownloadProgressReporter : IModelDownloadProgressReporter
    {
        public Task TrackAsync(string label, long? totalBytes, Func<IProgress<double>, Task> download, CancellationToken cancellationToken = default)
            => download(new Progress<double>());
    }

    /// <summary>Captures the choices passed to <see cref="IPromptService.SelectAsync{T}"/>.</summary>
    private sealed class RecordingPromptService : IPromptService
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
