// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Cli.Commands.Models;
using Foundry.Core.Errors;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using NSubstitute;

namespace Foundry.Cli.Tests.Commands.Models;

[Trait("Category", "Unit")]
public sealed class ModelUnloadCommandTests
{
    [Fact]
    public async Task Unload_KnownAlias_OfLoadedVariant_UnloadsThatVariantId()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        // Loaded variant with id "phi-4-mini-cuda-gpu" mapped to alias "phi-4-mini".
        // Typed-arg path consults ListLoadedAsync first so the *loaded* variant
        // wins regardless of which variant the resolver would otherwise pick.
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { LoadedVariant("phi-4-mini", "phi-4-mini-cuda-gpu") });

        var (exitCode, _, _) = await ModelLoadCommandTests.InvokeAsync(catalog, prompts: null,
            new[] { "model", "unload", "phi-4-mini" });

        Assert.Equal(0, exitCode);
        await catalog.Received(1).UnloadAsync("phi-4-mini-cuda-gpu", Arg.Any<CancellationToken>());
        // Resolver is bypassed because we found a loaded match — no GetAsync.
        await catalog.DidNotReceive().GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unload_KnownAlias_NoneLoaded_FallsThroughResolver()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<ModelListItem>());
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>()).Returns(Detail("phi-4-mini"));

        var (exitCode, _, _) = await ModelLoadCommandTests.InvokeAsync(catalog, prompts: null,
            new[] { "model", "unload", "phi-4-mini" });

        Assert.Equal(0, exitCode);
        // Resolver path → unload the resolved variant id (idempotent no-op
        // when not actually loaded; SDK handles that).
        await catalog.Received(1).UnloadAsync("phi-4-mini-id", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unload_UnknownAlias_ExitsThree()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("missing", Arg.Any<CancellationToken>()).Returns((ModelDetail?)null);
        catalog.ListAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<ModelListItem>());

        var (exitCode, _, jsonWriter) = await ModelLoadCommandTests.InvokeAsync(catalog, prompts: null,
            new[] { "--output", "json", "model", "unload", "missing" });

        Assert.Equal(3, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.Equal("MODEL_NOT_FOUND", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        await catalog.DidNotReceive().UnloadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unload_NoArg_TextMode_LaunchesLoadedOnlyPicker_ReturnsVariantId()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        // Loaded scope: only loaded variants surface in the picker. Each loaded
        // entry is a variant with its own id (e.g. "loaded-a-cuda-gpu") — the
        // picker must return that id, not the alias, so the SDK unloads the
        // exact variant the daemon reports as loaded.
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            LoadedVariant("loaded-x", "loaded-x-cpu"),
            LoadedVariant("loaded-a", "loaded-a-cuda-gpu"),
        });

        var prompts = new ModelLoadCommandTests.RecordingPromptService(answer: 0);
        var (exitCode, _, _) = await ModelLoadCommandTests.InvokeAsync(catalog, prompts,
            new[] { "model", "unload" });

        Assert.Equal(0, exitCode);
        // Sorted alphabetically by alias — "loaded-a" wins index 0.
        var aliases = prompts.LastChoices!.Cast<ModelCommandTree.LoadedVariantPickerEntry>()
            .Select(e => e.Item.Alias).ToArray();
        Assert.Equal(new[] { "loaded-a", "loaded-x" }, aliases);
        // Picker bypasses the resolver — unload targets the variant id directly.
        await catalog.Received(1).UnloadAsync("loaded-a-cuda-gpu", Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unload_NoArg_TextMode_NoLoadedModels_ExitsZeroWithFriendlyMessage()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<ModelListItem>());

        var prompts = new TestPromptService();
        var (exitCode, console, _) = await ModelLoadCommandTests.InvokeAsync(catalog, prompts,
            new[] { "model", "unload" });

        Assert.Equal(0, exitCode);
        Assert.Contains("No models are currently loaded", console.Output);
        await catalog.DidNotReceive().UnloadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unload_NoArg_JsonMode_ExitsTwoWithoutSideEffects()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        var (exitCode, _, jsonWriter) = await ModelLoadCommandTests.InvokeAsync(catalog, prompts: null,
            new[] { "--output", "json", "model", "unload" });

        Assert.Equal(2, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.Equal("INVALID_ARGUMENT", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        await catalog.DidNotReceive().UnloadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Unload_JsonMode_KnownAlias_EmitsSuccessEnvelope()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<ModelListItem>());
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>()).Returns(Detail("phi-4-mini"));

        var (exitCode, _, jsonWriter) = await ModelLoadCommandTests.InvokeAsync(catalog, prompts: null,
            new[] { "--output", "json", "model", "unload", "phi-4-mini" });

        Assert.Equal(0, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        await catalog.Received(1).UnloadAsync("phi-4-mini-id", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PickLoadedVariantIdAsync_NoLoaded_ReturnsNull()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<ModelListItem>());

        var picked = await ModelCommandTree.PickLoadedVariantIdAsync(
            catalog, new TestPromptService(), CancellationToken.None);

        Assert.Null(picked);
    }

    [Fact]
    public async Task PickLoadedVariantIdAsync_NonInteractive_ThrowsInvalidArgument()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { LoadedVariant("only-loaded", "only-loaded-cpu") });

        var prompts = new ThrowingPromptService(new NotSupportedException("not interactive"));

        var ex = await Assert.ThrowsAsync<FoundryException>(() =>
            ModelCommandTree.PickLoadedVariantIdAsync(catalog, prompts, CancellationToken.None));

        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("non-interactive", ex.Message, StringComparison.OrdinalIgnoreCase);
        // Hint should point at `model load`, not `model list --cached`,
        // because unload only acts on loaded models.
        Assert.Contains("foundry model load", ex.Hint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PickLoadedVariantIdAsync_ReturnsVariantIdNotAlias()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { LoadedVariant("phi-4-mini", "phi-4-mini-cuda-gpu") });

        var prompts = new ModelLoadCommandTests.RecordingPromptService(answer: 0);
        var picked = await ModelCommandTree.PickLoadedVariantIdAsync(catalog, prompts, CancellationToken.None);

        Assert.Equal("phi-4-mini-cuda-gpu", picked);
    }

    private static ModelDetail Detail(string alias) => new()
    {
        Alias = alias,
        Id = alias + "-id",
        DisplayName = alias.ToUpperInvariant(),
        Type = ModelType.Chat,
        Device = DeviceKind.Gpu,
        FileSizeMb = 1024,
        Cached = true,
        Variants = Array.Empty<ModelVariantInfo>(),
    };

    private static ModelListItem ListItem(string alias) => new()
    {
        Alias = alias,
        Id = alias + "-id",
        DisplayName = alias,
        Type = ModelType.Chat,
        Device = DeviceKind.Gpu,
        Cached = true,
    };

    /// <summary>
    /// Builds a loaded ModelListItem with an explicit variant id distinct
    /// from the alias — mirrors the real SDK shape where
    /// <c>ListLoadedAsync</c> returns ModelVariants whose Id is the variant
    /// id (e.g. "phi-4-mini-cuda-gpu") while Alias is the parent model name.
    /// </summary>
    private static ModelListItem LoadedVariant(string alias, string variantId) => new()
    {
        Alias = alias,
        Id = variantId,
        DisplayName = variantId,
        Type = ModelType.Chat,
        Device = DeviceKind.Gpu,
        Cached = true,
    };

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
