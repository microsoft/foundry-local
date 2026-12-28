// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Cli.Output;
using Foundry.Core.Config;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Cache;

public sealed class CacheCommandTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "foundry-cache-cmd-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { if (Directory.Exists(_tempDir)) Directory.Delete(_tempDir, recursive: true); }
        catch { }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheList_RendersCachedModels()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListCachedAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(new[]
        {
            Item("phi-4-mini", DeviceKind.Gpu, 2048, ep: "WebGpuExecutionProvider"),
        });
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns(new[]
        {
            Item("phi-4-mini", DeviceKind.Gpu, 2048),
        });
        var server = Substitute.For<IServerService>();
        server.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(new ServerStatus { State = DaemonState.Ready, Running = true });

        var (exit, console, _, _) = await InvokeAsync(["cache", "list"], catalog, server: server);

        Assert.Equal(0, exit);
        Assert.Contains("phi-4-mini", console.Output);
        Assert.Contains("2.0 GB", console.Output);
        Assert.Contains("GPU", console.Output);
        Assert.Contains("●", console.Output);

        var (_, _, writer, _) = await InvokeAsync(
            ["--output", "json", "cache", "list"], catalog, server: server);
        using var doc = JsonDocument.Parse(writer.ToString());
        Assert.Equal(
            "WebGpuExecutionProvider",
            doc.RootElement.GetProperty("models")[0].GetProperty("executionProvider").GetString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheList_FiltersByDeviceSearchLimitAndType()
    {
        var catalog = Catalog([
            Item("phi-4-mini", DeviceKind.Gpu, 2048),
            Item("whisper", DeviceKind.Cpu, 1024, ModelType.Speech),
            Item("qwen", DeviceKind.Gpu, 512),
        ]);

        var (exit, console, _, _) = await InvokeAsync(["cache", "list", "--device", "gpu", "--type", "chat", "--search", "q", "--limit", "1"], catalog);

        Assert.Equal(0, exit);
        Assert.Contains("qwen", console.Output);
        Assert.DoesNotContain("phi-4-mini", console.Output);
        Assert.DoesNotContain("whisper", console.Output);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheList_TextMode_AppliesLimitAfterLoadedSort()
    {
        var catalog = Catalog([
            Item("cold-model", DeviceKind.Cpu, 1024),
            Item("active-model", DeviceKind.Gpu, 2048),
            Item("warm-model", DeviceKind.Cpu, 512),
        ]);
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { Item("active-model", DeviceKind.Gpu, 2048) });
        var server = Substitute.For<IServerService>();
        server.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(new ServerStatus { State = DaemonState.Ready, Running = true });

        var (exit, console, _, _) = await InvokeAsync(["cache", "list", "--limit", "1"], catalog, server: server);

        Assert.Equal(0, exit);
        Assert.Contains("active-model", console.Output);
        Assert.DoesNotContain("cold-model", console.Output);
        Assert.DoesNotContain("warm-model", console.Output);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheList_Verbose_RendersCachePath()
    {
        var catalog = Catalog([Item("phi-4-mini", DeviceKind.Gpu, 2048, cachePath: @"C:\Models\phi")]);

        var (exit, console, _, _) = await InvokeAsync(["cache", "list", "--verbose"], catalog);

        Assert.Equal(0, exit);
        Assert.Contains(@"C:\Models\phi", console.Output);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheList_Variants_RendersCachedVariantInformation()
    {
        var catalog = Catalog([Item("phi-4-mini", DeviceKind.Gpu, 2048)]);
        catalog.ListVariantsAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(new[]
        {
            Variant("phi-4-mini", "CUDA", "phi-cuda", DeviceKind.Gpu, cached: true, cachePath: @"C:\Models\phi-cuda"),
            Variant("phi-4-mini", "CPU", "phi-cpu", DeviceKind.Cpu, cached: false),
        });
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns(new[] { Item("phi-cuda", DeviceKind.Gpu, 2048) });
        var server = Substitute.For<IServerService>();
        server.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(new ServerStatus { State = DaemonState.Ready, Running = true });

        var (exit, console, _, _) = await InvokeAsync(["cache", "list", "--variants", "--verbose"], catalog, server: server);

        Assert.Equal(0, exit);
        Assert.Contains("CUDA", console.Output);
        Assert.Contains("phi-cuda", console.Output);
        Assert.Contains(@"C:\Models\phi-cuda", console.Output);
        Assert.DoesNotContain("phi-cpu", console.Output);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheList_VariantsTextMode_AppliesLimitAfterLoadedSort()
    {
        var catalog = Catalog([Item("placeholder", DeviceKind.Cpu, 1)]);
        catalog.ListVariantsAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(new[]
        {
            Variant("a", "cold-variant", "cold-variant", DeviceKind.Cpu, cached: true),
            Variant("a", "active-variant", "active-variant-id", DeviceKind.Gpu, cached: true),
            Variant("a", "warm-variant", "warm-variant", DeviceKind.Gpu, cached: true),
        });
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>())
            .Returns(new[] { Item("active-variant", DeviceKind.Gpu, 2048) });
        var server = Substitute.For<IServerService>();
        server.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(new ServerStatus { State = DaemonState.Ready, Running = true });

        var (exit, console, _, _) = await InvokeAsync(["cache", "list", "--variants", "--limit", "1"], catalog, server: server);

        Assert.Equal(0, exit);
        Assert.Contains("active-variant", console.Output);
        Assert.DoesNotContain("cold-variant", console.Output);
        Assert.DoesNotContain("warm-variant", console.Output);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Unit")]
    public async Task CacheList_Variants_OnlyIncludesCachedRowsAcrossCatalogsBeforeLimit(bool json)
    {
        var catalog = Catalog([]);
        catalog.ListVariantsAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(new[]
        {
            Variant("local", "local-uncached", "local:0", DeviceKind.Cpu, cached: false, source: "Local"),
            Variant("public", "public-uncached", "public:1", DeviceKind.Cpu, cached: false),
            Variant("local", "local-cached", "local:1", DeviceKind.Cpu, cached: true, source: "Local"),
            Variant("public", "public-cached", "public:2", DeviceKind.Cpu, cached: true),
        });
        var args = new List<string> { "cache", "list", "--variants", "--limit", "1" };
        if (json)
        {
            args.AddRange(["--output", "json"]);
        }

        var (exit, console, writer, _) = await InvokeAsync(args.ToArray(), catalog);

        Assert.Equal(0, exit);
        if (json)
        {
            using var document = JsonDocument.Parse(writer.ToString());
            var variants = document.RootElement.GetProperty("variants").EnumerateArray().ToArray();
            var variant = Assert.Single(variants);
            Assert.Equal("local:1", variant.GetProperty("variantId").GetString());
            Assert.Equal("Local", variant.GetProperty("source").GetString());
            Assert.True(variant.GetProperty("cached").GetBoolean());
        }
        else
        {
            Assert.Contains("local-cached", console.Output);
            Assert.Contains("Source", console.Output);
            Assert.Contains("Local", console.Output);
            Assert.DoesNotContain("public-cached", console.Output);
            Assert.DoesNotContain("local-uncached", console.Output);
            Assert.DoesNotContain("public-uncached", console.Output);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheList_LocalEntry_RendersSourceAndPathInTextAndJson()
    {
        var catalog = Catalog([
            Item("local-model", DeviceKind.Cpu, 100, cachePath: @"C:\registered\local", source: "Local"),
        ]);

        var (textExit, console, _, _) = await InvokeAsync(["cache", "list", "--verbose"], catalog);
        var (jsonExit, _, writer, _) = await InvokeAsync(["cache", "list", "--verbose", "--output", "json"], catalog);

        Assert.Equal(0, textExit);
        Assert.Equal(0, jsonExit);
        Assert.Contains("local-model", console.Output);
        Assert.Contains("Source", console.Output);
        Assert.Contains("Local", console.Output);
        Assert.Contains(@"C:\registered\local", console.Output);
        using var document = JsonDocument.Parse(writer.ToString());
        var model = Assert.Single(document.RootElement.GetProperty("models").EnumerateArray());
        Assert.Equal("local-model-id", model.GetProperty("id").GetString());
        Assert.Equal("Local", model.GetProperty("source").GetString());
        Assert.Equal(@"C:\registered\local", model.GetProperty("cachePath").GetString());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheList_WhenDaemonNotRunning_DoesNotQueryLoadedModels()
    {
        var catalog = Catalog([Item("phi-4-mini", DeviceKind.Gpu, 2048)]);
        var server = Substitute.For<IServerService>();
        server.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(new ServerStatus { State = null, Running = false });

        var (exit, console, _, _) = await InvokeAsync(["cache", "list"], catalog, server: server);

        Assert.Equal(0, exit);
        Assert.Contains("phi-4-mini", console.Output);
        Assert.Contains("·", console.Output);
        Assert.DoesNotContain("○", console.Output);
        await catalog.DidNotReceive().ListLoadedAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheLs_AliasMatchesList()
    {
        var items = new[] { Item("phi-4-mini", DeviceKind.Gpu, 2048) };

        var (_, listConsole, _, _) = await InvokeAsync(["cache", "list"], Catalog(items));
        var (_, lsConsole, _, _) = await InvokeAsync(["cache", "ls"], Catalog(items));

        Assert.Equal(listConsole.Output, lsConsole.Output);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheLocation_JsonIncludesDefaultPath()
    {
        var (_, _, writer, _) = await InvokeAsync(["--output", "json", "cache", "location"], Catalog([]));

        using var doc = JsonDocument.Parse(writer.ToString());
        var path = doc.RootElement.GetProperty("path").GetString();
        Assert.EndsWith(Path.Combine("cache", "models"), path);
        Assert.False(doc.RootElement.GetProperty("userSet").GetBoolean());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheCd_Force_StoresPathAndStopsServer()
    {
        var newCache = Path.Combine(_tempDir, "models");
        Directory.CreateDirectory(newCache);
        var server = Substitute.For<IServerService>();

        var (exit, _, _, config) = await InvokeAsync(["cache", "cd", newCache, "--force"], Catalog([]), server: server);

        Assert.Equal(0, exit);
        Assert.Equal(Path.GetFullPath(newCache), config.Load().CacheDirectory);
        await server.Received(1).StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheCd_Force_SameEffectivePath_DoesNotStopServer()
    {
        var defaultCache = Path.Combine(_tempDir, "cache", "models");
        Directory.CreateDirectory(defaultCache);
        var server = Substitute.For<IServerService>();

        var (exit, _, _, config) = await InvokeAsync(["cache", "cd", defaultCache, "--force"], Catalog([]), server: server);

        Assert.Equal(0, exit);
        Assert.Equal(Path.GetFullPath(defaultCache), config.Load().CacheDirectory);
        await server.DidNotReceive().StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheCd_InvalidPath_ReturnsInvalidArgumentWithoutStoppingServer()
    {
        var server = Substitute.For<IServerService>();

        var (exit, _, _, _) = await InvokeAsync(["cache", "cd", "bad\0path", "--force"], Catalog([]), server: server);

        Assert.Equal(2, exit);
        await server.DidNotReceive().StopAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheRemove_Model_Force_RemovesResolvedCachedId()
    {
        var catalog = Catalog([Item("phi-4-mini", DeviceKind.Gpu, 2048)]);

        var (exit, _, _, _) = await InvokeAsync(["cache", "remove", "phi-4-mini", "--force"], catalog);

        Assert.Equal(0, exit);
        await catalog.Received(1).RemoveFromCacheAsync("phi-4-mini-id", Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheClear_Force_RemovesAllCachedModels()
    {
        var catalog = Catalog([
            Item("a", DeviceKind.Cpu, 100),
            Item("b", DeviceKind.Gpu, 200),
        ]);

        var (exit, _, _, _) = await InvokeAsync(["cache", "clear", "--force"], catalog);

        Assert.Equal(0, exit);
        await catalog.Received(1).RemoveFromCacheAsync("a-id", Arg.Any<CancellationToken>());
        await catalog.Received(1).RemoveFromCacheAsync("b-id", Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheRemove_NoTarget_Force_RemovesOnlyPublicModels()
    {
        var catalog = Catalog([
            Item("public", DeviceKind.Cpu, 100, source: "Public"),
            Item("local", DeviceKind.Cpu, 200, source: "Local"),
        ]);

        var (exit, _, _, _) = await InvokeAsync(["cache", "remove", "--force"], catalog);

        Assert.Equal(0, exit);
        await catalog.Received(1).RemoveFromCacheAsync("public-id", Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().RemoveFromCacheAsync("local-id", Arg.Any<CancellationToken>());
        await catalog.Received(1).RemoveFromCacheAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().UnregisterAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheRemove_JsonWithoutTargetOrForce_LeavesCacheUntouched()
    {
        var catalog = Catalog([Item("a", DeviceKind.Cpu, 100), Item("b", DeviceKind.Gpu, 200)]);

        var (exit, _, _, _) = await InvokeAsync(["--output", "json", "cache", "remove"], catalog);

        Assert.Equal(2, exit);
        await catalog.DidNotReceive().RemoveFromCacheAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheRemove_Json_WhenNothingCached_UsesMutationEnvelope()
    {
        var catalog = Catalog([]);

        var (exit, _, writer, _) = await InvokeAsync(["--output", "json", "cache", "remove", "--force"], catalog);

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(writer.ToString());
        Assert.True(doc.RootElement.GetProperty("success").GetBoolean());
        Assert.Equal("No cached models to remove.", doc.RootElement.GetProperty("message").GetString());
        Assert.False(doc.RootElement.TryGetProperty("info", out _));
        await catalog.DidNotReceive().RemoveFromCacheAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("text", "")]
    [InlineData("text", " ")]
    [InlineData("json", "")]
    [InlineData("json", " ")]
    public async Task CacheRemove_ExplicitBlankTargetWithForce_LeavesCacheUntouched(string output, string target)
    {
        var catalog = Catalog([Item("a", DeviceKind.Cpu, 100)]);

        var (exit, console, writer, _) =
            await InvokeAsync(["--output", output, "cache", "remove", target, "--force"], catalog);

        Assert.Equal(2, exit);
        Assert.Contains("Model name cannot be empty.", writer.ToString() + console.Output);
        await catalog.DidNotReceive().RemoveFromCacheAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheRemove_NotCachedModel_ReturnsInvalidArgument()
    {
        var catalog = Catalog([Item("cached", DeviceKind.Cpu, 100)]);
        catalog.GetAsync("uncached", Arg.Any<CancellationToken>()).Returns(new ModelDetail
        {
            Alias = "uncached",
            Id = "uncached-id",
            DisplayName = "Uncached",
            Type = ModelType.Chat,
            Device = DeviceKind.Cpu,
            Cached = false,
        });

        var (exit, _, _, _) = await InvokeAsync(["cache", "remove", "uncached", "--force"], catalog);

        Assert.Equal(2, exit);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CacheRemove_VariantIdResolvingToCachedSibling_RemovesIt()
    {
        // Regression: `cache list` displays one row per parent alias (using the
        // SDK's SelectedVariant id), but a different sibling variant may be
        // cached. Typing that variant id at `cache rm` must succeed instead of
        // throwing "is not cached", because detail.Cached is authoritative for
        // the resolved variant.
        var catalog = Catalog([Item("model-a", DeviceKind.Gpu, 500)]); // parent row
        catalog.GetAsync("model-a-cuda-gpu", Arg.Any<CancellationToken>()).Returns(new ModelDetail
        {
            Alias = "model-a",
            Id = "model-a-cuda-gpu:4",
            DisplayName = "Model A (CUDA)",
            Type = ModelType.Chat,
            Device = DeviceKind.Gpu,
            Cached = true,
        });

        var (exit, _, _, _) = await InvokeAsync(["cache", "remove", "model-a-cuda-gpu", "--force"], catalog);

        Assert.Equal(0, exit);
        await catalog.Received(1).RemoveFromCacheAsync("model-a-cuda-gpu:4", Arg.Any<CancellationToken>());
    }

    private async Task<(int ExitCode, TestConsole Console, StringWriter Writer, IConfigService Config)> InvokeAsync(
        string[] args,
        IModelCatalogService catalog,
        TestPromptService? prompts = null,
        IServerService? server = null)
        => await InvokeWithConfigAsync(args, catalog, prompts, server);

    private async Task<(int ExitCode, TestConsole Console, StringWriter Writer, IConfigService Config)> InvokeWithConfigAsync(
        string[] args,
        IModelCatalogService catalog,
        TestPromptService? prompts,
        IServerService? server)
    {
        Directory.CreateDirectory(_tempDir);
        var paths = new TestPathProvider(_tempDir);
        var config = new ConfigService(paths);
        var console = new TestConsole();
        console.Profile.Width = 200;
        var writer = new StringWriter();
        prompts ??= new TestPromptService();
        if (server is null)
        {
            server = Substitute.For<IServerService>();
            server.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(new ServerStatus { State = null, Running = false });
        }

        Func<OutputMode, ServiceProvider> factory = mode =>
        {
            var services = new ServiceCollection();
            services.AddSingleton(catalog);
            services.AddSingleton(server);
            services.AddSingleton<IConfigPathProvider>(paths);
            services.AddSingleton<IConfigService>(config);
            services.AddSingleton<IPromptService>(prompts);
            services.AddSingleton<IOutputRenderer>(_ => mode == OutputMode.Json
                ? new JsonRenderer(writer)
                : new TextRenderer(console, writer));
            return services.BuildServiceProvider();
        };

        var exit = await Program.InvokeAsync(args, writer, Program.BuildRootCommand(factory));
        return (exit, console, writer, config);
    }

    private static IModelCatalogService Catalog(IReadOnlyList<ModelListItem> cached)
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListCachedAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(cached);
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<ModelListItem>());
        catalog.ListVariantsAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Array.Empty<ModelVariantRow>());
        foreach (var item in cached)
        {
            catalog.GetAsync(item.Alias, Arg.Any<CancellationToken>()).Returns(new ModelDetail
            {
                Alias = item.Alias,
                Id = item.Id,
                DisplayName = item.DisplayName,
                Type = item.Type,
                Device = item.Device,
                FileSizeMb = item.FileSizeMb,
                Cached = item.Cached,
            });
        }
        return catalog;
    }

    private static ModelListItem Item(
        string alias,
        DeviceKind device,
        int sizeMb,
        ModelType type = ModelType.Chat,
        string? cachePath = null,
        string? ep = null,
        string source = "Public") => new()
    {
        Alias = alias,
        Source = source,
        Id = alias + "-id",
        DisplayName = alias,
        Type = type,
        Device = device,
        ExecutionProvider = ep,
        FileSizeMb = sizeMb,
        Cached = true,
        CachePath = cachePath,
    };

    private static ModelVariantRow Variant(
        string alias,
        string variantName,
        string variantId,
        DeviceKind device,
        bool cached,
        string? cachePath = null,
        string source = "Public") => new()
        {
            Alias = alias,
            Source = source,
            VariantName = variantName,
            VariantId = variantId,
            Type = ModelType.Chat,
            Device = device,
            ExecutionProvider = variantName,
            FileSizeMb = 2048,
            Cached = cached,
            CachePath = cachePath,
        };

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
