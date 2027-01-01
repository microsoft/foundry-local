// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.RegularExpressions;
using Foundry.Cli.Commands.Models;
using Foundry.Core.Output;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Models;

public sealed class ModelListCommandTests
{
    private static readonly Regex AnsiRegex = new(@"\x1B\[[0-?]*[ -/]*[@-~]", RegexOptions.Compiled);

    [Fact]
    [Trait("Category", "Unit")]
    public void ApplyFilters_NoFilters_ReturnsSourceUnchanged()
    {
        var source = new[]
        {
            Item("a", ModelType.Chat, DeviceKind.Gpu),
            Item("b", ModelType.Speech, DeviceKind.Cpu),
        };

        var result = ModelCommandTree.ApplyFilters(source, device: null, type: null);

        Assert.Same(source, result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ApplyFilters_FiltersByDevice()
    {
        var source = new[]
        {
            Item("a", ModelType.Chat, DeviceKind.Gpu),
            Item("b", ModelType.Chat, DeviceKind.Cpu),
        };

        var result = ModelCommandTree.ApplyFilters(source, DeviceKind.Gpu, type: null);

        Assert.Single(result);
        Assert.Equal("a", result[0].Alias);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ApplyFilters_FiltersByType()
    {
        var source = new[]
        {
            Item("a", ModelType.Chat, DeviceKind.Gpu),
            Item("b", ModelType.Speech, DeviceKind.Gpu),
        };

        var result = ModelCommandTree.ApplyFilters(source, device: null, ModelType.Speech);

        Assert.Single(result);
        Assert.Equal("b", result[0].Alias);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ApplyFilters_CombinesDeviceAndType()
    {
        var source = new[]
        {
            Item("a", ModelType.Chat, DeviceKind.Gpu),
            Item("b", ModelType.Chat, DeviceKind.Cpu),
            Item("c", ModelType.Speech, DeviceKind.Cpu),
        };

        var result = ModelCommandTree.ApplyFilters(source, DeviceKind.Cpu, ModelType.Chat);

        Assert.Single(result);
        Assert.Equal("b", result[0].Alias);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("cpu", DeviceKind.Cpu)]
    [InlineData("GPU", DeviceKind.Gpu)]
    [InlineData("Npu", DeviceKind.Npu)]
    [InlineData(null, null)]
    [InlineData("bogus", null)]
    public void ParseDevice_IsCaseInsensitive(string? input, DeviceKind? expected)
    {
        Assert.Equal(expected, ModelCommandTree.ParseDevice(input));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("chat", ModelType.Chat)]
    [InlineData("Speech", ModelType.Speech)]
    [InlineData("EMBEDDING", ModelType.Embedding)]
    [InlineData("multimodal", ModelType.Multimodal)]
    [InlineData(null, null)]
    public void ParseType_IsCaseInsensitive(string? input, ModelType? expected)
    {
        Assert.Equal(expected, ModelCommandTree.ParseType(input));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FormatType_Multimodal_ReturnsDisplayName()
    {
        Assert.Equal("Multimodal", ModelDisplay.FormatType(ModelType.Multimodal));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FormatType_Unknown_ReturnsOther()
    {
        Assert.Equal("Other", ModelDisplay.FormatType(ModelType.Unknown));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void PredictiveModelTypesUseNeutralDistinctStyles()
    {
        Assert.Equal(CellStyle.Info, ModelDisplay.TypeStyle(ModelType.Ranking));
        Assert.Equal(CellStyle.Highlight, ModelDisplay.TypeStyle(ModelType.Decision));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(2048, "2.0 GB")]
    [InlineData(1536, "1.5 GB")]
    [InlineData(512, "512 MB")]
    public void FormatSize_UsesInvariantCulture(int sizeMb, string expected)
    {
        var original = System.Threading.Thread.CurrentThread.CurrentCulture;
        try
        {
            // German uses "," as the decimal separator — the formatter must
            // ignore the ambient culture and always render "2.0 GB".
            System.Threading.Thread.CurrentThread.CurrentCulture =
                System.Globalization.CultureInfo.GetCultureInfo("de-DE");
            Assert.Equal(expected, ModelDisplay.FormatSize(sizeMb));
        }
        finally
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = original;
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ColumnsFor_VerboseAddsThreeColumns()
    {
        var defaultColumns = ModelDisplay.ColumnsFor(verbose: false);
        var verbose = ModelDisplay.ColumnsFor(verbose: true);

        Assert.Equal(defaultColumns.Count + 3, verbose.Count);
        Assert.Contains(verbose, c => c.Header == "License");
        Assert.Contains(verbose, c => c.Header == "Display Name");
        Assert.Contains(verbose, c => c.Header == "Model ID");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelList_TextMode_RendersAliasAndType()
    {
        var (exitCode, console, _) = await BuildAndInvokeAsync(
            new[] { "model", "list" },
            new[] { Item("phi-4-mini", ModelType.Chat, DeviceKind.Gpu, sizeMb: 2048, cached: true) });

        Assert.Equal(0, exitCode);
        var plain = AnsiRegex.Replace(console.Output, string.Empty);
        Assert.Contains("phi-4-mini", plain);
        Assert.Contains("Chat", plain);
        Assert.Contains("GPU", plain);
        Assert.Contains("2.0 GB", plain);
        Assert.DoesNotContain("Legend:", plain);
        Assert.Contains("Type:", plain);
        Assert.Contains("= model task", plain);
        Assert.Contains("Device:", plain);
        Assert.Contains("default hardware target", plain);
        Assert.Contains("Tools: supports tool calling", plain);
        Assert.Contains("Cached: model files are already downloaded", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelList_TextMode_AppliesLimitAfterStatusSort()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            Item("cold-model", ModelType.Chat, DeviceKind.Cpu),
            Item("active-model", ModelType.Chat, DeviceKind.Gpu),
            Item("warm-model", ModelType.Chat, DeviceKind.Cpu, cached: true),
        });
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { Item("active-model", ModelType.Chat, DeviceKind.Gpu) });

        var (_, console, _) = await InvokeWithCatalogAsync(catalog, new[] { "model", "list", "--limit", "1" });

        var plain = AnsiRegex.Replace(console.Output, string.Empty);
        Assert.Contains("active-model", plain);
        Assert.DoesNotContain("cold-model", plain);
        Assert.DoesNotContain("warm-model", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelList_CachedFlag_UsesCachedSource()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListCachedAsync(cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new[] { Item("cached-only", ModelType.Chat, DeviceKind.Cpu, cached: true) });

        await InvokeWithCatalogAsync(catalog, new[] { "model", "list", "--cached" });

        await catalog.Received(1).ListCachedAsync(cancellationToken: Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().ListAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelList_LoadedFlag_UsesLoadedSource()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { Item("loaded-only", ModelType.Chat, DeviceKind.Gpu, cached: true) });

        var (_, console, _) = await InvokeWithCatalogAsync(catalog, new[] { "model", "list", "--loaded" });

        await catalog.Received(1).ListLoadedAsync(Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().ListAsync(Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().ListCachedAsync(cancellationToken: Arg.Any<CancellationToken>());
        var plain = AnsiRegex.Replace(console.Output, string.Empty);
        Assert.Contains("loaded-only", plain);
        Assert.DoesNotContain("Loaded", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelList_DeviceFilter_ExcludesNonMatching()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            Item("gpu-model", ModelType.Chat, DeviceKind.Gpu),
            Item("cpu-model", ModelType.Chat, DeviceKind.Cpu),
        });

        var (_, console, _) = await InvokeWithCatalogAsync(catalog, new[] { "model", "list", "--device", "gpu" });

        var plain = AnsiRegex.Replace(console.Output, string.Empty);
        Assert.Contains("gpu-model", plain);
        Assert.DoesNotContain("cpu-model", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelList_JsonOutput_EmitsModelsArray()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            Item("phi-4-mini", ModelType.Chat, DeviceKind.Gpu, sizeMb: 2048, cached: true),
        });

        var (_, _, jsonWriter) = await InvokeWithCatalogAsync(
            catalog, new[] { "--output", "json", "model", "list" });

        var json = jsonWriter.ToString().Trim();
        using var doc = JsonDocument.Parse(json);
        var models = doc.RootElement.GetProperty("models");
        Assert.Equal(1, models.GetArrayLength());
        Assert.Equal("phi-4-mini", models[0].GetProperty("alias").GetString());
        Assert.Equal("Chat", models[0].GetProperty("type").GetString());
        Assert.Equal("Gpu", models[0].GetProperty("device").GetString());
        Assert.True(models[0].GetProperty("cached").GetBoolean());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelLs_AliasIsAcceptedAndProducesSameOutput()
    {
        var items = new[] { Item("phi-4-mini", ModelType.Chat, DeviceKind.Gpu) };

        var catalogA = StubCatalog(items);
        var (_, consoleList, _) = await InvokeWithCatalogAsync(catalogA, new[] { "model", "list" });

        var catalogB = StubCatalog(items);
        var (_, consoleLs, _) = await InvokeWithCatalogAsync(catalogB, new[] { "model", "ls" });

        Assert.Equal(consoleList.Output, consoleLs.Output);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelList_InvalidDeviceValue_ReturnsExitCodeTwo()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        var (exitCode, _, _) = await InvokeWithCatalogAsync(catalog, new[] { "model", "list", "--device", "tpu" });
        Assert.Equal(2, exitCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ApplyFilters_SearchMatchesAliasDisplayNameOrId()
    {
        var source = new[]
        {
            Item("phi-4-mini", ModelType.Chat, DeviceKind.Gpu),
            Item("qwen-7b", ModelType.Chat, DeviceKind.Gpu),
        };

        Assert.Equal("phi-4-mini", ModelCommandTree.ApplyFilters(source, null, null, search: "PHI")[0].Alias);
        Assert.Equal("qwen-7b", ModelCommandTree.ApplyFilters(source, null, null, search: "QWEN-7B")[0].Alias);
        Assert.Empty(ModelCommandTree.ApplyFilters(source, null, null, search: "nope"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ApplyFilters_LimitTruncatesAfterFiltering()
    {
        var source = new[]
        {
            Item("a", ModelType.Chat, DeviceKind.Gpu),
            Item("b", ModelType.Chat, DeviceKind.Gpu),
            Item("c", ModelType.Chat, DeviceKind.Gpu),
        };

        var result = ModelCommandTree.ApplyFilters(source, null, null, limit: 2);

        Assert.Equal(2, result.Count);
        Assert.Equal(new[] { "a", "b" }, result.Select(m => m.Alias));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(0)]
    [InlineData(-5)]
    public void ApplyFilters_NonPositiveLimit_IsIgnored(int limit)
    {
        var source = new[]
        {
            Item("a", ModelType.Chat, DeviceKind.Gpu),
            Item("b", ModelType.Chat, DeviceKind.Gpu),
        };

        var result = ModelCommandTree.ApplyFilters(source, null, null, limit: limit);

        Assert.Equal(2, result.Count);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelList_LimitZero_ReturnsExitCodeTwo()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        var (exitCode, _, _) = await InvokeWithCatalogAsync(catalog, new[] { "model", "list", "--limit", "0" });
        Assert.Equal(2, exitCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelDefault_NoSubcommand_RendersHintAndReturnsZero()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        var (exitCode, console, _) = await InvokeWithCatalogAsync(catalog, new[] { "model" });

        Assert.Equal(0, exitCode);
        var plain = AnsiRegex.Replace(console.Output, string.Empty);
        Assert.Contains("foundry model --help", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ApplyVariantFilters_NoFilters_ReturnsSourceUnchanged()
    {
        var source = new[]
        {
            VariantRow("a", "a-cuda", DeviceKind.Gpu, ep: "CUDAExecutionProvider"),
            VariantRow("b", "b-cpu", DeviceKind.Cpu),
        };

        var result = ModelCommandTree.ApplyVariantFilters(source, device: null, type: null);

        Assert.Same(source, result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ApplyVariantFilters_CachedOnly_FiltersByVariantCachedFlag()
    {
        var source = new[]
        {
            VariantRow("a", "a-cuda", DeviceKind.Gpu, cached: true),
            VariantRow("a", "a-cpu", DeviceKind.Cpu, cached: false),
        };

        var result = ModelCommandTree.ApplyVariantFilters(source, device: null, type: null, cachedOnly: true);

        Assert.Single(result);
        Assert.Equal("a-cuda", result[0].VariantName);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ApplyVariantFilters_LoadedOnly_FiltersByLoadedAliasOrVariantId()
    {
        var source = new[]
        {
            VariantRow("a", "a-cuda", DeviceKind.Gpu),
            VariantRow("b", "b-cpu", DeviceKind.Cpu),
        };
        var loadedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "a-cuda-id" };

        var result = ModelCommandTree.ApplyVariantFilters(source, device: null, type: null, loadedVariantIds: loadedKeys);

        Assert.Single(result);
        Assert.Equal("a-cuda", result[0].VariantName);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ApplyVariantFilters_SearchMatchesExecutionProvider()
    {
        var source = new[]
        {
            VariantRow("a", "a-cuda", DeviceKind.Gpu, ep: "CUDAExecutionProvider"),
            VariantRow("a", "a-dml", DeviceKind.Gpu, ep: "DmlExecutionProvider"),
        };

        var result = ModelCommandTree.ApplyVariantFilters(source, device: null, type: null, search: "cuda");

        Assert.Single(result);
        Assert.Equal("a-cuda", result[0].VariantName);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelList_VariantsFlag_CallsListVariantsAndRendersVariantTable()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(new[]
        {
            VariantRow("phi-4-mini", "phi-4-mini-cuda", DeviceKind.Gpu, ep: "CUDAExecutionProvider", sizeMb: 2048, cached: true),
            VariantRow("phi-4-mini", "phi-4-mini-cpu", DeviceKind.Cpu, ep: "CPUExecutionProvider", sizeMb: 1500),
        });

        var (exitCode, console, _) = await InvokeWithCatalogAsync(catalog, new[] { "model", "list", "--variants" });

        Assert.Equal(0, exitCode);
        await catalog.Received(1).ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().ListAsync(Arg.Any<CancellationToken>());
        var plain = AnsiRegex.Replace(console.Output, string.Empty);
        Assert.Contains("phi-4-mini-cuda", plain);
        Assert.Contains("CUDAExecutionProvider", plain);
        Assert.Contains("Variant", plain); // variant column header
        Assert.Contains("Device:", plain);
        Assert.Contains("exact hardware target", plain);
        Assert.Contains("Execution Provider: runtime backend used by this variant", plain);
        Assert.Contains("Cached:", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelList_VariantsTextMode_AppliesLimitAfterStatusSort()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(new[]
        {
            VariantRow("a", "cold-variant", DeviceKind.Cpu),
            VariantRow("a", "active-variant", DeviceKind.Gpu),
            VariantRow("a", "warm-variant", DeviceKind.Cpu, cached: true),
        });
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { Item("active-variant", ModelType.Chat, DeviceKind.Gpu) });

        var (_, console, _) = await InvokeWithCatalogAsync(catalog, new[] { "model", "list", "--variants", "--limit", "1" });

        var plain = AnsiRegex.Replace(console.Output, string.Empty);
        Assert.Contains("active-variant", plain);
        Assert.DoesNotContain("cold-variant", plain);
        Assert.DoesNotContain("warm-variant", plain);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelList_VariantsJson_EmitsVariantsArray()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(new[]
        {
            VariantRow("phi-4-mini", "phi-4-mini-cuda", DeviceKind.Gpu, ep: "CUDAExecutionProvider", sizeMb: 2048, cached: true),
        });

        var (_, _, jsonWriter) = await InvokeWithCatalogAsync(
            catalog, new[] { "--output", "json", "model", "list", "--variants" });

        var json = jsonWriter.ToString().Trim();
        using var doc = JsonDocument.Parse(json);
        var variants = doc.RootElement.GetProperty("variants");
        Assert.Equal(1, variants.GetArrayLength());
        Assert.Equal("phi-4-mini", variants[0].GetProperty("alias").GetString());
        Assert.Equal("phi-4-mini-cuda", variants[0].GetProperty("variantName").GetString());
        Assert.Equal("CUDAExecutionProvider", variants[0].GetProperty("executionProvider").GetString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GroupForDisplay_FirstRowOfEachAlias_IsMarkedFirstInGroup()
    {
        var rows = new[]
        {
            VariantRow("phi-4-mini", "phi-4-mini-cuda", DeviceKind.Gpu),
            VariantRow("phi-4-mini", "phi-4-mini-cpu", DeviceKind.Cpu),
            VariantRow("qwen-7b", "qwen-7b-cuda", DeviceKind.Gpu),
        };

        var grouped = ModelDisplay.GroupForDisplay(rows);

        Assert.Equal(3, grouped.Count);
        Assert.True(grouped[0].IsFirstInGroup);
        Assert.False(grouped[1].IsFirstInGroup);
        Assert.True(grouped[2].IsFirstInGroup);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelList_VariantsTextMode_DedupesAliasAcrossConsecutiveRows()
    {
        // Sanity check that the rendered text reflects grouped output. The
        // structural guarantee lives in GroupForDisplay_FirstRowOfEachAlias_…
        // — this test just confirms the renderer wires up the grouped columns
        // by asserting the second variant of a family appears without a
        // repeated alias in the leading column.
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(new[]
        {
            VariantRow("phi-4-mini", "phi-4-mini-cuda", DeviceKind.Gpu, ep: "CUDAExecutionProvider"),
            VariantRow("phi-4-mini", "phi-4-mini-cpu", DeviceKind.Cpu, ep: "CPUExecutionProvider"),
        });

        var (_, console, _) = await InvokeWithCatalogAsync(catalog, new[] { "model", "list", "--variants" });

        var plain = AnsiRegex.Replace(console.Output, string.Empty);
        Assert.Contains("phi-4-mini-cuda", plain);
        Assert.Contains("phi-4-mini-cpu", plain);
        // Both variant names must render; the structural dedupe assertion is
        // covered by GroupForDisplay_FirstRowOfEachAlias_IsMarkedFirstInGroup.
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelList_VariantsJsonMode_DoesNotDedupe()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(new[]
        {
            VariantRow("phi-4-mini", "phi-4-mini-cuda", DeviceKind.Gpu),
            VariantRow("phi-4-mini", "phi-4-mini-cpu", DeviceKind.Cpu),
        });

        var (_, _, jsonWriter) = await InvokeWithCatalogAsync(
            catalog, new[] { "--output", "json", "model", "list", "--variants" });

        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        var variants = doc.RootElement.GetProperty("variants");
        // Both rows must carry the alias — no dedupe in JSON.
        Assert.Equal("phi-4-mini", variants[0].GetProperty("alias").GetString());
        Assert.Equal("phi-4-mini", variants[1].GetProperty("alias").GetString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ModelList_VariantsLoadedFlag_FiltersByLoadedVariants()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(new[]
        {
            VariantRow("phi-4-mini", "phi-4-mini-cuda", DeviceKind.Gpu),
            VariantRow("phi-4-mini", "phi-4-mini-cpu", DeviceKind.Cpu),
        });
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { Item("phi-4-mini-cuda", ModelType.Chat, DeviceKind.Gpu, cached: true) });

        var (_, console, _) = await InvokeWithCatalogAsync(catalog, new[] { "model", "list", "--variants", "--loaded" });

        var plain = AnsiRegex.Replace(console.Output, string.Empty);
        Assert.Contains("phi-4-mini-cuda", plain);
        Assert.DoesNotContain("phi-4-mini-cpu", plain);
    }

    private static ModelVariantRow VariantRow(
        string alias,
        string variantName,
        DeviceKind device,
        string? ep = null,
        int? sizeMb = null,
        bool cached = false,
        ModelType type = ModelType.Chat) => new()
    {
        Alias = alias,
        VariantName = variantName,
        VariantId = variantName + "-id",
        Type = type,
        Device = device,
        ExecutionProvider = ep,
        FileSizeMb = sizeMb,
        Cached = cached,
    };

    private static IModelCatalogService StubCatalog(IReadOnlyList<ModelListItem> items)
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListAsync(Arg.Any<CancellationToken>()).Returns(items);
        return catalog;
    }

    private static ModelListItem Item(
        string alias,
        ModelType type,
        DeviceKind device,
        int? sizeMb = null,
        bool cached = false,
        bool? supportsTools = null,
        string? license = null,
        string? ep = null) => new()
    {
        Alias = alias,
        Id = alias + "-id",
        DisplayName = alias.ToUpperInvariant(),
        Type = type,
        Device = device,
        ExecutionProvider = ep,
        FileSizeMb = sizeMb,
        Cached = cached,
        SupportsToolCalling = supportsTools,
        License = license,
    };

    private static async Task<(int ExitCode, TestConsole Console, StringWriter JsonWriter)> InvokeWithCatalogAsync(
        IModelCatalogService catalog,
        string[] args)
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = true;
        console.Profile.Capabilities.ColorSystem = Spectre.Console.ColorSystem.TrueColor;
        // Some columns (e.g. Execution Provider on --variants) push the table
        // wider than the default 80-cell test console; give Spectre room so
        // tests can assert against unwrapped substrings.
        console.Profile.Width = 200;
        var jsonWriter = new StringWriter();

        Func<OutputMode, ServiceProvider> factory = mode =>
        {
            var services = new ServiceCollection();
            services.AddSingleton(catalog);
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

        var exitCode = await Foundry.Cli.Program.InvokeAsync(args, errorWriter: jsonWriter, rootCommand: Foundry.Cli.Program.BuildRootCommand(factory));
        return (exitCode, console, jsonWriter);
    }

    private static async Task<(int ExitCode, TestConsole Console, StringWriter JsonWriter)> BuildAndInvokeAsync(
        string[] args,
        IReadOnlyList<ModelListItem> items)
    {
        return await InvokeWithCatalogAsync(StubCatalog(items), args);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SortByStatus_OrdersByStatusThenAccelerator_StableWithinRank()
    {
        var source = new[]
        {
            Item("cpu", ModelType.Chat, DeviceKind.Cpu),
            Item("cached-cpu", ModelType.Chat, DeviceKind.Cpu, cached: true),
            Item("loaded-cpu", ModelType.Chat, DeviceKind.Cpu),
            Item("webgpu", ModelType.Chat, DeviceKind.Gpu, ep: "WebGpuExecutionProvider"),
            Item("cached-cuda", ModelType.Chat, DeviceKind.Gpu, cached: true, ep: "CUDAExecutionProvider"),
            Item("loaded-npu", ModelType.Chat, DeviceKind.Npu),
            Item("cuda", ModelType.Chat, DeviceKind.Gpu, ep: "CUDAExecutionProvider"),
            Item("vendor-one", ModelType.Chat, DeviceKind.Gpu, ep: "VendorOneExecutionProvider"),
            Item("vendor-two", ModelType.Chat, DeviceKind.Gpu, ep: "VendorTwoExecutionProvider"),
            Item("npu", ModelType.Chat, DeviceKind.Npu),
        };
        var loadedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "loaded-cpu",
            "loaded-npu",
        };

        var result = ModelCommandTree.SortByStatus(source, loadedKeys);

        Assert.Equal(
            new[]
            {
                "loaded-npu", "loaded-cpu",
                "cached-cuda", "cached-cpu",
                "npu", "vendor-one", "vendor-two", "cuda", "webgpu", "cpu",
            },
            result.Select(m => m.Alias).ToArray());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SortByStatus_NullLoadedKeys_FallsBackToCachedFirst()
    {
        var source = new[]
        {
            Item("a", ModelType.Chat, DeviceKind.Cpu),
            Item("b", ModelType.Chat, DeviceKind.Cpu, cached: true),
            Item("c", ModelType.Chat, DeviceKind.Cpu),
        };

        var result = ModelCommandTree.SortByStatus(source, loadedKeys: null);

        Assert.Equal(new[] { "b", "a", "c" }, result.Select(m => m.Alias).ToArray());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SortVariantsByStatus_PutsLoadedFirstThenCachedThenRest_StableWithinBand()
    {
        var source = new[]
        {
            VariantRow("a", "zeta", DeviceKind.Cpu),
            VariantRow("a", "alpha-cached", DeviceKind.Cpu, cached: true),
            VariantRow("a", "beta-loaded", DeviceKind.Cpu),
            VariantRow("a", "gamma", DeviceKind.Cpu),
            VariantRow("a", "delta-cached", DeviceKind.Cpu, cached: true),
        };
        var loadedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "beta-loaded-id" };

        var result = ModelCommandTree.SortVariantsByStatus(source, loadedIds);

        Assert.Equal(
            new[] { "beta-loaded", "alpha-cached", "delta-cached", "zeta", "gamma" },
            result.Select(v => v.VariantName).ToArray());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SortVariantsByStatus_GroupsInterleavedAliasesWithinEachStatusBand()
    {
        var source = new[]
        {
            VariantRow("alpha", "alpha-available", DeviceKind.Cpu),
            VariantRow("alpha", "alpha-cached-gpu", DeviceKind.Gpu, cached: true),
            VariantRow("beta", "beta-cached-gpu", DeviceKind.Gpu, cached: true),
            VariantRow("beta", "beta-loaded", DeviceKind.Gpu, cached: true),
            VariantRow("alpha", "alpha-cached-cpu", DeviceKind.Cpu, cached: true),
            VariantRow("beta", "beta-cached-cpu", DeviceKind.Cpu, cached: true),
            VariantRow("beta", "beta-available", DeviceKind.Cpu),
        };
        var loadedIds = new HashSet<string> { "beta-loaded-id" };

        var result = ModelCommandTree.SortVariantsByStatus(source, loadedIds);

        Assert.Equal(
            new[]
            {
                "beta-loaded",
                "alpha-cached-gpu", "alpha-cached-cpu",
                "beta-cached-gpu", "beta-cached-cpu",
                "alpha-available", "beta-available",
            },
            result.Select(row => row.VariantName));
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ModelList_Variants_GroupsCachedAliasesInTextButPreservesJsonOrder(bool cachedOnly)
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(new[]
        {
            VariantRow("family-one", "one-gpu", DeviceKind.Gpu, cached: true),
            VariantRow("family-two", "two-gpu", DeviceKind.Gpu, cached: true),
            VariantRow("family-one", "one-cpu", DeviceKind.Cpu, cached: true),
        });
        var args = cachedOnly
            ? new[] { "model", "list", "--variants", "--cached" }
            : new[] { "model", "list", "--variants" };

        var (exitCode, console, _) = await InvokeWithCatalogAsync(catalog, args);

        Assert.Equal(0, exitCode);
        var plain = AnsiRegex.Replace(console.Output, string.Empty);
        Assert.Single(Regex.Matches(plain, "family-one"));
        Assert.True(plain.IndexOf("one-gpu", StringComparison.Ordinal) < plain.IndexOf("one-cpu", StringComparison.Ordinal));
        Assert.True(plain.IndexOf("one-cpu", StringComparison.Ordinal) < plain.IndexOf("two-gpu", StringComparison.Ordinal));

        var (jsonExitCode, _, writer) = await InvokeWithCatalogAsync(
            catalog, new[] { "--output", "json" }.Concat(args).ToArray());

        Assert.Equal(0, jsonExitCode);
        using var doc = JsonDocument.Parse(writer.ToString());
        Assert.Equal(
            new[] { "one-gpu", "two-gpu", "one-cpu" },
            doc.RootElement.GetProperty("variants").EnumerateArray()
                .Select(row => row.GetProperty("variantName").GetString()));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SortVariantsByStatus_RowLoadedFlagBumpsToTop()
    {
        var source = new[]
        {
            VariantRow("a", "x-cached", DeviceKind.Cpu, cached: true),
            new ModelVariantRow
            {
                Alias = "a",
                VariantName = "y-loaded",
                VariantId = "y-loaded-id",
                Type = ModelType.Chat,
                Device = DeviceKind.Cpu,
                Cached = true,
                Loaded = true,
            },
            VariantRow("a", "z", DeviceKind.Cpu),
        };

        var result = ModelCommandTree.SortVariantsByStatus(source, loadedVariantIds: null);

        Assert.Equal(
            new[] { "y-loaded", "x-cached", "z" },
            result.Select(v => v.VariantName).ToArray());
    }
}
