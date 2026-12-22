// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.RegularExpressions;
using Foundry.Cli.Commands.Models;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Models;

public sealed class ModelInfoCommandTests
{
    private static readonly Regex AnsiRegex = new(@"\x1B\[[0-?]*[ -/]*[@-~]", RegexOptions.Compiled);

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelInfo_TextMode_RendersSummaryAndVariants()
    {
        var detail = Detail("phi-4-mini",
            variants: new[]
            {
                Variant("phi-4-mini-cuda", DeviceKind.Gpu, ep: "CUDAExecutionProvider", sizeMb: 2048, cached: true),
                Variant("phi-4-mini-cpu", DeviceKind.Cpu, ep: "CPUExecutionProvider", sizeMb: 1500, cached: false),
            });

        var (exitCode, console, _) = await InvokeAsync(detail, new[] { "model", "info", "phi-4-mini" });

        Assert.Equal(0, exitCode);
        var plain = AnsiRegex.Replace(console.Output, string.Empty);
        Assert.Contains("phi-4-mini", plain);
        Assert.Contains("Publisher", plain);
        Assert.Contains("phi-4-mini-cuda", plain);
        Assert.Contains("CUDAExecutionProvider", plain);
        Assert.Contains("GPU", plain);
        // Variant-specific fields must NOT leak into the summary table.
        Assert.DoesNotContain("Display Name", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelInfo_NoVariants_RendersSelfVariantRowSoPerVariantFieldsStillAppear()
    {
        // Model with no variants: per-variant fields (Model ID, Device, Size,
        // Cached) must still surface — synthesized from the parent ModelDetail.
        var detail = Detail("standalone", variants: Array.Empty<ModelVariantInfo>());

        var (exitCode, console, _) = await InvokeAsync(detail, new[] { "model", "info", "standalone" });

        Assert.Equal(0, exitCode);
        var plain = AnsiRegex.Replace(console.Output, string.Empty);
        Assert.Contains("STANDALONE", plain); // DisplayName from helper
        Assert.Contains("standalone-id", plain); // Id surfaces in the variant table
        Assert.Contains("GPU", plain);
        Assert.Contains("2.0 GB", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelInfo_JsonMode_EmitsModelEnvelope()
    {
        var detail = Detail("phi-4-mini");

        var (_, _, jsonWriter) = await InvokeAsync(detail, new[] { "--output", "json", "model", "info", "phi-4-mini" });

        var json = jsonWriter.ToString().Trim();
        using var doc = JsonDocument.Parse(json);
        var model = doc.RootElement.GetProperty("model");
        Assert.Equal("phi-4-mini", model.GetProperty("alias").GetString());
        Assert.Equal("Chat", model.GetProperty("type").GetString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelInfo_UnknownAlias_ExitsThree()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("missing", Arg.Any<CancellationToken>()).Returns((ModelDetail?)null);

        var (exitCode, _, jsonWriter) = await InvokeWithCatalogAsync(
            catalog, prompts: null, new[] { "--output", "json", "model", "info", "missing" });

        Assert.Equal(3, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.Equal("MODEL_NOT_FOUND", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelInfo_NoAliasInJsonMode_ExitsTwo()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        var (exitCode, _, jsonWriter) = await InvokeWithCatalogAsync(
            catalog, prompts: null, new[] { "--output", "json", "model", "info" });

        Assert.Equal(2, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.Equal("INVALID_ARGUMENT", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        await catalog.DidNotReceive().GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelInfo_NoAliasInTextMode_TriggersPicker()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            ListItem("alpha", cached: false),
            ListItem("beta", cached: true),
        });
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<ModelListItem>());
        catalog.GetAsync("beta", Arg.Any<CancellationToken>()).Returns(Detail("beta"));

        var prompts = new TestPromptService();
        // Picker order: Loaded → Cached → Available. With nothing loaded, "beta"
        // (cached) comes first; the test asserts we receive a real entry of the
        // correct wrapper type by selecting it directly.
        prompts.EnqueueSelect(new ModelCommandTree.ModelPickerEntry(
            ListItem("beta", cached: true), ModelCommandTree.PickerStatus.Cached));

        var (exitCode, _, _) = await InvokeWithCatalogAsync(
            catalog, prompts, new[] { "model", "info" });

        Assert.Equal(0, exitCode);
        await catalog.Received(1).GetAsync("beta", Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PickModelAliasAsync_OrdersLoadedThenCachedThenAvailable()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            ListItem("available-z", cached: false),
            ListItem("loaded-x", cached: true),
            ListItem("cached-y", cached: true),
        });
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns(new[] { ListItem("loaded-x", cached: true) });

        var prompts = new RecordingPromptService();
        await ModelCommandTree.PickModelAliasAsync(catalog, prompts, CancellationToken.None);

        var aliases = prompts.LastChoices!.Cast<ModelCommandTree.ModelPickerEntry>()
            .Select(e => e.Item.Alias).ToArray();
        Assert.Equal(new[] { "loaded-x", "cached-y", "available-z" }, aliases);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PickModelAliasAsync_ToleratesListLoadedFailure()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListAsync(Arg.Any<CancellationToken>()).Returns(new[] { ListItem("only", cached: false) });
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns<Task<IReadOnlyList<ModelListItem>>>(_ =>
            throw new InvalidOperationException("daemon not running"));

        var prompts = new TestPromptService();
        prompts.EnqueueSelect(new ModelCommandTree.ModelPickerEntry(
            ListItem("only", cached: false), ModelCommandTree.PickerStatus.Available));

        var alias = await ModelCommandTree.PickModelAliasAsync(catalog, prompts, CancellationToken.None);

        Assert.Equal("only", alias);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PickModelAliasAsync_ListLoadedCancellation_PropagatesNotSwallowed()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListAsync(Arg.Any<CancellationToken>()).Returns(new[] { ListItem("only", cached: false) });
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns<Task<IReadOnlyList<ModelListItem>>>(_ =>
            throw new OperationCanceledException("user aborted"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ModelCommandTree.PickModelAliasAsync(catalog, new TestPromptService(), CancellationToken.None));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task PickModelAliasAsync_NonInteractiveTerminal_ThrowsInvalidArgument()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListAsync(Arg.Any<CancellationToken>()).Returns(new[] { ListItem("only", cached: false) });
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<ModelListItem>());

        var prompts = new ThrowingPromptService(new NotSupportedException("not interactive"));

        var ex = await Assert.ThrowsAsync<FoundryException>(() =>
            ModelCommandTree.PickModelAliasAsync(catalog, prompts, CancellationToken.None));

        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("non-interactive", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelInfo_TextMode_MultimodalModel_ShowsVisionRow()
    {
        var detail = Detail("vision-mini", type: ModelType.Multimodal);

        var (_, console, _) = await InvokeAsync(detail, new[] { "model", "info", "vision-mini" });

        var plain = AnsiRegex.Replace(console.Output, string.Empty);
        Assert.Contains("Vision", plain);
        Assert.Contains("Yes", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelInfo_TextMode_ChatModel_OmitsVisionRow()
    {
        var detail = Detail("phi-4-mini", type: ModelType.Chat);

        var (_, console, _) = await InvokeAsync(detail, new[] { "model", "info", "phi-4-mini" });

        var plain = AnsiRegex.Replace(console.Output, string.Empty);
        Assert.DoesNotContain("Vision", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelInfo_JsonMode_MultimodalModel_EmitsInputModalities()
    {
        var detail = Detail("vision-mini", type: ModelType.Multimodal);

        var (_, _, jsonWriter) = await InvokeAsync(detail, new[] { "--output", "json", "model", "info", "vision-mini" });

        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        var modalities = doc.RootElement.GetProperty("inputModalities");
        var values = modalities.EnumerateArray().Select(e => e.GetString()).ToArray();
        Assert.Contains("text", values);
        Assert.Contains("image", values);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelInfo_JsonMode_ChatModel_OmitsInputModalities()
    {
        var detail = Detail("phi-4-mini", type: ModelType.Chat);

        var (_, _, jsonWriter) = await InvokeAsync(detail, new[] { "--output", "json", "model", "info", "phi-4-mini" });

        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.False(doc.RootElement.TryGetProperty("inputModalities", out _));
    }

    private static ModelDetail Detail(
        string alias,
        IReadOnlyList<ModelVariantInfo>? variants = null,
        ModelType type = ModelType.Chat) => new()
    {
        Alias = alias,
        Id = alias + "-id",
        DisplayName = alias.ToUpperInvariant(),
        Type = type,
        Device = DeviceKind.Gpu,
        Publisher = "Microsoft",
        License = "MIT",
        Capabilities = "chat,tools",
        FileSizeMb = 2048,
        ContextLength = 4096,
        SupportsToolCalling = true,
        Cached = true,
        Variants = variants ?? Array.Empty<ModelVariantInfo>(),
    };

    private static ModelVariantInfo Variant(
        string id,
        DeviceKind device,
        string? ep = null,
        int? sizeMb = null,
        bool cached = false) => new()
    {
        Id = id,
        DisplayName = id,
        Device = device,
        ExecutionProvider = ep,
        FileSizeMb = sizeMb,
        Cached = cached,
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

    private static Task<(int ExitCode, TestConsole Console, StringWriter JsonWriter)> InvokeAsync(
        ModelDetail detail,
        string[] args)
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync(detail.Alias, Arg.Any<CancellationToken>()).Returns(detail);
        return InvokeWithCatalogAsync(catalog, prompts: null, args);
    }

    private static async Task<(int ExitCode, TestConsole Console, StringWriter JsonWriter)> InvokeWithCatalogAsync(
        IModelCatalogService catalog,
        IPromptService? prompts,
        string[] args)
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Capabilities.ColorSystem = ColorSystem.TrueColor;
        // The variants table has 6 columns including the long "Execution Provider"
        // values — give Spectre enough horizontal room to render them inline so
        // tests can assert against unwrapped substrings.
        console.Profile.Width = 200;
        var jsonWriter = new StringWriter();

        Func<OutputMode, ServiceProvider> factory = mode =>
        {
            var services = new ServiceCollection();
            services.AddSingleton(catalog);
            services.AddSingleton<IPromptService>(prompts ?? new TestPromptService());
            if (mode == OutputMode.Json)
            {
                services.AddSingleton<IOutputRenderer>(_ => new Foundry.Core.Output.JsonRenderer(jsonWriter));
            }
            else
            {
                services.AddSingleton<IOutputRenderer>(_ => new Foundry.Cli.Output.TextRenderer(console, jsonWriter));
            }
            return services.BuildServiceProvider();
        };

        var exitCode = await Foundry.Cli.Program.InvokeAsync(
            args,
            errorWriter: jsonWriter,
            rootCommand: Foundry.Cli.Program.BuildRootCommand(factory));
        return (exitCode, console, jsonWriter);
    }

    /// <summary>Captures the choices passed to <see cref="IPromptService.SelectAsync{T}"/> for ordering assertions.</summary>
    private sealed class RecordingPromptService : IPromptService
    {
        public System.Collections.IEnumerable? LastChoices { get; private set; }

        public Task<T> SelectAsync<T>(string title, IEnumerable<T> choices, CancellationToken cancellationToken = default)
            where T : notnull
        {
            var materialized = choices.ToArray();
            LastChoices = materialized;
            return Task.FromResult(materialized[0]);
        }

        public Task<bool> ConfirmAsync(string question, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string> TextInputAsync(string prompt, string? placeholder = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    /// <summary>Stub that always throws on <see cref="SelectAsync"/> — simulates Spectre's
    /// non-interactive-terminal failure mode.</summary>
    private sealed class ThrowingPromptService : IPromptService
    {
        private readonly Exception _toThrow;
        public ThrowingPromptService(Exception toThrow) => _toThrow = toThrow;

        public Task<T> SelectAsync<T>(string title, IEnumerable<T> choices, CancellationToken cancellationToken = default)
            where T : notnull => throw _toThrow;

        public Task<bool> ConfirmAsync(string question, CancellationToken cancellationToken = default) =>
            throw _toThrow;

        public Task<string> TextInputAsync(string prompt, string? placeholder = null, CancellationToken cancellationToken = default) =>
            throw _toThrow;
    }
}
