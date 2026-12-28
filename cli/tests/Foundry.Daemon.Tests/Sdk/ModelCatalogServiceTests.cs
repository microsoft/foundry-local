// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Sdk;
using Microsoft.AI.Foundry.Local;
using NSubstitute;

namespace Foundry.Daemon.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class ModelCatalogServiceTests
{
    [Fact]
    public async Task ListAsync_LocalSdkPathFailure_PreservesAllEntriesAndAuthoritativeCacheState()
    {
        var publicModel = StubModel("public", "public:1", cachedSnapshot: true);
        var badModel = StubModel("capability-test", "capability-test:1", cachedSnapshot: false);
        var goodModel = StubModel("local", "local:1", cachedSnapshot: false);
        badModel.GetPathAsync(Arg.Any<CancellationToken>()).Returns(
            Task.FromException<string>(new FoundryLocalException(
                "Cannot get path for capability-test:1", FoundryLocalErrorCode.Internal)));
        goodModel.GetPathAsync(Arg.Any<CancellationToken>()).Returns(@"C:\registered\local");
        var publicCatalog = EmptyCatalog();
        publicCatalog.ListModelsAsync(Arg.Any<CancellationToken>()).Returns([publicModel]);
        publicCatalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns([]);
        var localCatalog = EmptyCatalog();
        localCatalog.ListModelsAsync(Arg.Any<CancellationToken>()).Returns([badModel, goodModel]);
        localCatalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns([badModel, goodModel]);
        var service = CreateService(publicCatalog, localCatalog);

        var items = await service.ListAsync();

        Assert.Equal(["public:1", "capability-test:1", "local:1"], items.Select(item => item.Id));
        Assert.Equal(["Public", "Local", "Local"], items.Select(item => item.Source));
        Assert.False(items[0].Cached);
        Assert.True(items[1].Cached);
        Assert.True(items[2].Cached);
        Assert.Null(items[1].CachePath);
        Assert.Equal(@"C:\registered\local", items[2].CachePath);
        await badModel.Received(1).GetPathAsync(CancellationToken.None);
        await AssertModelNotMutatedAsync(badModel);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetAsync_LocalSdkPathFailure_PreservesDetailWithNullModelPath(bool cached)
    {
        var model = StubModel("capability-test", "capability-test:1", cachedSnapshot: !cached);
        model.GetPathAsync(Arg.Any<CancellationToken>()).Returns(
            Task.FromException<string>(new FoundryLocalException(
                "Cannot get path for capability-test:1", FoundryLocalErrorCode.Internal)));
        var localCatalog = EmptyCatalog();
        localCatalog.GetModelVariantAsync(model.Id, Arg.Any<CancellationToken>()).Returns(model);
        localCatalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns(cached ? [model] : []);
        var service = CreateService(EmptyCatalog(), localCatalog);

        var detail = await service.GetAsync(model.Id);

        Assert.NotNull(detail);
        Assert.Equal("capability-test:1", detail.Id);
        Assert.Equal("Local", detail.Source);
        Assert.Equal(cached, detail.Cached);
        Assert.Null(detail.ModelPath);
        await model.Received(1).GetPathAsync(CancellationToken.None);
        await AssertModelNotMutatedAsync(model);
    }

    [Theory]
    [InlineData("cached")]
    [InlineData("loaded")]
    [InlineData("variants")]
    public async Task StateViews_LocalSdkPathFailure_PreservesEntryWithNullCachePath(string view)
    {
        var model = StubModel("capability-test", "capability-test:1", cachedSnapshot: false);
        model.GetPathAsync(Arg.Any<CancellationToken>()).Returns(
            Task.FromException<string>(new FoundryLocalException(
                "Cannot get path for capability-test:1", FoundryLocalErrorCode.Internal)));
        var parent = StubModel("capability-test", model.Id, cachedSnapshot: false, model);
        var localCatalog = EmptyCatalog();
        localCatalog.ListModelsAsync(Arg.Any<CancellationToken>()).Returns([parent]);
        localCatalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns([model]);
        localCatalog.GetLoadedModelsAsync(Arg.Any<CancellationToken>()).Returns([model]);
        var service = CreateService(EmptyCatalog(), localCatalog);

        if (view == "variants")
        {
            var row = Assert.Single(await service.ListVariantsAsync(includeCachePath: true));

            Assert.Equal("capability-test:1", row.VariantId);
            Assert.Equal("Local", row.Source);
            Assert.True(row.Cached);
            Assert.Null(row.CachePath);
        }
        else
        {
            var item = Assert.Single(view == "cached"
                ? await service.ListCachedAsync(includeCachePath: true)
                : await service.ListLoadedAsync());

            Assert.Equal("capability-test:1", item.Id);
            Assert.Equal("Local", item.Source);
            Assert.True(item.Cached);
            Assert.Null(item.CachePath);
        }

        await model.Received(1).GetPathAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task CatalogProjection_LocalPathCancellation_Propagates(
        bool getDetail, bool sdkCancellation, bool wrapped)
    {
        using var cts = new CancellationTokenSource();
        var model = StubModel("capability-test", "capability-test:1", cachedSnapshot: false);
        Exception expected = sdkCancellation
            ? new FoundryLocalException("Path lookup cancelled", FoundryLocalErrorCode.OperationCancelled)
            : new OperationCanceledException(cts.Token);
        if (wrapped)
        {
            expected = new FoundryLocalException("Path lookup failed", expected);
        }
        model.GetPathAsync(cts.Token).Returns(Task.FromException<string>(expected));
        var localCatalog = EmptyCatalog();
        localCatalog.ListModelsAsync(cts.Token).Returns([model]);
        localCatalog.GetModelVariantAsync(model.Id, cts.Token).Returns(model);
        localCatalog.GetCachedModelsAsync(cts.Token).Returns([model]);
        var service = CreateService(EmptyCatalog(), localCatalog, cts.Token);

        var exception = await Record.ExceptionAsync(async () =>
        {
            if (getDetail)
            {
                await service.GetAsync(model.Id, cts.Token);
            }
            else
            {
                await service.ListAsync(cts.Token);
            }
        });

        Assert.Same(expected, exception);
        await model.Received(1).GetPathAsync(cts.Token);
    }

    [Fact]
    public async Task ToListItemAsync_CachedSiblingWithUncachedSelectedParent_DoesNotLookupParentPath()
    {
        var selected = StubModel("alias", "model-gpu:1", cachedSnapshot: true);
        var cachedSibling = StubModel("alias", "model-cpu:1", cachedSnapshot: false);
        var parent = StubModel("alias", selected.Id, cachedSnapshot: true, selected, cachedSibling);
        parent.GetPathAsync(Arg.Any<CancellationToken>()).Returns(@"C:\must-not-be-used");
        var cachedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { cachedSibling.Id };

        // Cache-path projection targets the selected ID, not a cached sibling.
        // Local registered-folder display has separate service-level semantics.
        var item = await ModelMapper.ToListItemAsync(
            parent, includeCachePath: true, cancellationToken: CancellationToken.None,
            cachedVariantIds: cachedIds);

        Assert.Equal(selected.Id, item.Id);
        Assert.True(item.Cached);
        await parent.DidNotReceive().GetPathAsync(Arg.Any<CancellationToken>());
        Assert.Null(item.CachePath);
        await selected.DidNotReceive().GetPathAsync(Arg.Any<CancellationToken>());
        await cachedSibling.DidNotReceive().GetPathAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(CatalogType.Public, false)]
    [InlineData(CatalogType.Public, true)]
    [InlineData(CatalogType.Local, false)]
    [InlineData(CatalogType.Local, true)]
    public async Task CatalogProjection_SdkSelectedCachedCpu_IsNotReplacedByGpu(CatalogType catalogType, bool getDetail)
    {
        var cpu = StubModel("alias", "model-cpu:1", true, DeviceType.CPU, "CPUExecutionProvider");
        var gpu = StubModel("alias", "model-gpu:1", false, DeviceType.GPU, "CUDAExecutionProvider");
        var parent = StubModel("alias", "model-cpu:1", true, cpu, gpu);
        var selectedInfo = cpu.Info;
        parent.Info.Returns(selectedInfo);
        parent.GetPathAsync(Arg.Any<CancellationToken>()).Returns(@"C:\sdk-selected");
        cpu.GetPathAsync(Arg.Any<CancellationToken>()).Returns(@"C:\cpu-sibling");
        gpu.GetPathAsync(Arg.Any<CancellationToken>()).Returns(@"C:\gpu-sibling");
        var catalog = EmptyCatalog();
        catalog.ListModelsAsync(Arg.Any<CancellationToken>()).Returns([parent]);
        catalog.GetModelAsync("alias", Arg.Any<CancellationToken>()).Returns(parent);
        catalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns([cpu]);
        var otherCatalog = EmptyCatalog();
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, Arg.Any<CancellationToken>())
            .Returns(catalogType == CatalogType.Public ? catalog : otherCatalog);
        provider.GetCatalogAsync(CatalogType.Local, Arg.Any<CancellationToken>())
            .Returns(catalogType == CatalogType.Local ? catalog : otherCatalog);
        var service = new ModelCatalogService(provider);
        var source = catalogType == CatalogType.Local ? "Local" : "Public";
        var path = catalogType == CatalogType.Local ? @"C:\sdk-selected" : null;

        if (getDetail)
        {
            var detail = await service.GetAsync("alias");

            Assert.NotNull(detail);
            Assert.Equal("model-cpu:1", detail.Id);
            Assert.Equal(DeviceKind.Cpu, detail.Device);
            Assert.True(detail.Cached);
            Assert.Equal(source, detail.Source);
            Assert.Equal(path, detail.ModelPath);
            Assert.Equal(["model-cpu:1", "model-gpu:1"], detail.Variants.Select(variant => variant.Id));
        }
        else
        {
            var item = Assert.Single(await service.ListAsync());

            Assert.Equal("model-cpu:1", item.Id);
            Assert.Equal(DeviceKind.Cpu, item.Device);
            Assert.Equal("CPUExecutionProvider", item.ExecutionProvider);
            Assert.True(item.Cached);
            Assert.Equal(source, item.Source);
            Assert.Equal(path, item.CachePath);
        }

        await cpu.DidNotReceive().GetPathAsync(Arg.Any<CancellationToken>());
        await gpu.DidNotReceive().GetPathAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("CUDAExecutionProvider")]
    [InlineData(null)]
    public async Task ListAsync_SdkCatalogEntry_RemainsVisibleWithoutAvailableEp(string? executionProvider)
    {
        var model = StubModel("alias", "model-gpu:1", false, DeviceType.GPU, executionProvider);
        var catalog = EmptyCatalog();
        catalog.ListModelsAsync(Arg.Any<CancellationToken>()).Returns([model]);
        catalog.GetModelAsync("alias", Arg.Any<CancellationToken>()).Returns(model);
        var service = CreateService(catalog, EmptyCatalog());

        var item = Assert.Single(await service.ListAsync());

        Assert.Equal("model-gpu:1", item.Id);
        Assert.Equal(executionProvider, item.ExecutionProvider);
        Assert.Equal("model-gpu:1", (await service.GetAsync("alias"))?.Id);
    }

    [Fact]
    public async Task GetAsync_SdkAliasIsNull_DoesNotSelectEnumeratedSiblingButPreservesExplicitId()
    {
        // The variant's versionless ID must differ from the alias: otherwise
        // the existing explicit versionless-ID fallback legitimately matches.
        var gpu = StubModel("alias", "model-gpu:1", false, DeviceType.GPU, "CUDAExecutionProvider");
        var parent = StubModel("alias", "model-gpu:1", false, gpu);
        var catalog = EmptyCatalog();
        catalog.ListModelsAsync(Arg.Any<CancellationToken>()).Returns([parent]);
        catalog.GetModelVariantAsync("model-gpu:1", Arg.Any<CancellationToken>()).Returns(gpu);
        var service = CreateService(catalog, EmptyCatalog());

        Assert.Null(await service.GetAsync("alias"));
        Assert.Null(await service.ResolveModelIdAsync("alias"));
        var explicitModel = await service.GetAsync("model-gpu:1");
        Assert.NotNull(explicitModel);
        Assert.Equal("model-gpu:1", explicitModel.Id);
        Assert.Equal(DeviceKind.Gpu, explicitModel.Device);
    }

    [Theory]
    [InlineData("download", false)]
    [InlineData("download", true)]
    [InlineData("remove", false)]
    public async Task CacheOperations_RejectLocalModelsBeforeSdkSideEffects(string operation, bool force)
    {
        var localModel = StubModel("local", "local-generic-cpu:1", true);
        var publicCatalog = EmptyCatalog();
        var localCatalog = EmptyCatalog();
        localCatalog.GetModelAsync("local", Arg.Any<CancellationToken>()).Returns(localModel);
        var service = CreateService(publicCatalog, localCatalog);

        var exception = await Assert.ThrowsAsync<FoundryException>(() => operation == "download"
            ? service.DownloadAsync("local", force: force)
            : service.RemoveFromCacheAsync("local"));

        Assert.Equal(ErrorCode.InvalidArgument, exception.ErrorCode);
        Assert.Contains("foundry model unregister \"local-generic-cpu:1\"", exception.Hint);
        await localModel.DidNotReceive().IsCachedAsync(Arg.Any<CancellationToken>());
        await localModel.DidNotReceive().RemoveFromCacheAsync(Arg.Any<CancellationToken>());
        await localModel.DidNotReceive().DownloadAsync(Arg.Any<Action<float>?>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("download", false)]
    [InlineData("download", true)]
    [InlineData("remove", false)]
    public async Task CacheOperations_PreservePublicModelBehavior(string operation, bool force)
    {
        using var cts = new CancellationTokenSource();
        var publicModel = StubModel("public", "public:1", true);
        publicModel.IsCachedAsync(cts.Token).Returns(true);
        var publicCatalog = EmptyCatalog();
        publicCatalog.GetModelAsync("public", cts.Token).Returns(publicModel);
        var localCatalog = EmptyCatalog();
        var service = CreateService(publicCatalog, localCatalog, cts.Token);

        if (operation == "download")
        {
            await service.DownloadAsync("public", force: force, cancellationToken: cts.Token);

            await publicModel.Received(1).DownloadAsync(Arg.Any<Action<float>?>(), cts.Token);
            await publicModel.Received(force ? 1 : 0).RemoveFromCacheAsync(cts.Token);
            await publicModel.Received(force ? 1 : 0).IsCachedAsync(cts.Token);
        }
        else
        {
            await service.RemoveFromCacheAsync("public", cts.Token);

            await publicModel.Received(1).RemoveFromCacheAsync(cts.Token);
            await publicModel.DidNotReceive().DownloadAsync(Arg.Any<Action<float>?>(), Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task ResolveModelIdAsync_ResolvesExactVariantWithoutCacheLookup()
    {
        var model = Substitute.For<IModel>();
        model.Id.Returns("model:cuda:2");
        var catalog = Substitute.For<ICatalog>();
        catalog.GetModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((IModel?)null);
        catalog.GetModelVariantAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((IModel?)null);
        using var cts = new CancellationTokenSource();
        catalog.GetModelVariantAsync("model:cuda:2", cts.Token).Returns(model);
        var localCatalog = EmptyCatalog();
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(cts.Token).Returns(catalog);
        provider.GetCatalogAsync(CatalogType.Public, cts.Token).Returns(catalog);
        provider.GetCatalogAsync(CatalogType.Local, cts.Token).Returns(localCatalog);
        var service = new ModelCatalogService(provider);

        Assert.Equal("model:cuda:2", await service.ResolveModelIdAsync("model:cuda:2", cts.Token));
        Assert.Null(await service.ResolveModelIdAsync("missing:99", cts.Token));
        await catalog.DidNotReceive().GetCachedModelsAsync(Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().ListModelsAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveModelIdAsync_DoesNotFetchCacheOrMapDetails()
    {
        var model = Substitute.For<IModel>();
        model.Id.Returns("model:cuda:2");
        var catalog = Substitute.For<ICatalog>();
        catalog.GetModelAsync("alias", Arg.Any<CancellationToken>()).Returns(model);
        var localCatalog = EmptyCatalog();
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(Arg.Any<CancellationToken>()).Returns(catalog);
        provider.GetCatalogAsync(CatalogType.Public, Arg.Any<CancellationToken>()).Returns(catalog);
        provider.GetCatalogAsync(CatalogType.Local, Arg.Any<CancellationToken>()).Returns(localCatalog);
        var service = new ModelCatalogService(provider);

        var id = await service.ResolveModelIdAsync("alias");

        Assert.Equal("model:cuda:2", id);
        await catalog.DidNotReceive().GetCachedModelsAsync(Arg.Any<CancellationToken>());
        _ = model.DidNotReceive().Info;
        _ = model.DidNotReceive().Variants;
    }

    [Fact]
    public async Task ListVariantsAsync_UsesExactCachedVariantIds()
    {
        var cuda = StubModel("alias", "model:cuda", cachedSnapshot: false);
        var cpu = StubModel("alias", "model:cpu", cachedSnapshot: false);
        var parent = StubModel("alias", "model:cpu", cachedSnapshot: false, cuda, cpu);

        // GetCachedModelsAsync returns the cached model object, whose Variants
        // collection may still contain uncached siblings. Only the returned
        // model id itself is authoritative cache membership.
        cuda.Variants.Returns([cuda, cpu]);

        var catalog = Substitute.For<ICatalog>();
        catalog.ListModelsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(new List<IModel> { parent }));
        catalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns([cuda]);

        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, Arg.Any<CancellationToken>()).Returns(catalog);
        provider.GetCatalogAsync(CatalogType.Local, Arg.Any<CancellationToken>()).Returns(Substitute.For<ICatalog>());
        var service = new ModelCatalogService(provider);

        var rows = await service.ListVariantsAsync();

        Assert.True(rows.Single(r => r.VariantId == "model:cuda").Cached);
        Assert.False(rows.Single(r => r.VariantId == "model:cpu").Cached);
    }

    [Theory]
    [InlineData(CatalogType.Public)]
    [InlineData(CatalogType.Local)]
    public async Task StateViews_PreserveExactSdkIdsPathsAndCatalogSource(CatalogType catalogType)
    {
        var cpu = StubModel("alias", "model:cpu", true, DeviceType.CPU, "CPUExecutionProvider");
        var cuda = StubModel("alias", "model:cuda", false, DeviceType.GPU, "CUDAExecutionProvider");
        cpu.GetPathAsync(Arg.Any<CancellationToken>()).Returns(@"C:\models\cpu");
        cuda.GetPathAsync(Arg.Any<CancellationToken>()).Returns(@"C:\models\cuda");
        var parent = StubModel("alias", "model:cpu", true, cpu, cuda);
        var catalog = EmptyCatalog();
        catalog.ListModelsAsync(Arg.Any<CancellationToken>()).Returns([parent]);
        catalog.GetModelAsync("alias", Arg.Any<CancellationToken>()).Returns(parent);
        catalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns([cpu]);
        catalog.GetLoadedModelsAsync(Arg.Any<CancellationToken>()).Returns([cpu]);
        var otherCatalog = EmptyCatalog();
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, Arg.Any<CancellationToken>())
            .Returns(catalogType == CatalogType.Public ? catalog : otherCatalog);
        provider.GetCatalogAsync(CatalogType.Local, Arg.Any<CancellationToken>())
            .Returns(catalogType == CatalogType.Local ? catalog : otherCatalog);
        var service = new ModelCatalogService(provider);
        var source = catalogType == CatalogType.Local ? "Local" : "Public";

        var cached = Assert.Single(await service.ListCachedAsync(includeCachePath: true));
        var loaded = Assert.Single(await service.ListLoadedAsync());
        Assert.Equal("model:cpu", cached.Id);
        Assert.Equal("CPUExecutionProvider", cached.ExecutionProvider);
        Assert.Equal(@"C:\models\cpu", cached.CachePath);
        Assert.Equal(source, cached.Source);
        Assert.Equal("model:cpu", loaded.Id);
        Assert.Equal("CPUExecutionProvider", loaded.ExecutionProvider);
        Assert.Equal(source, loaded.Source);

        var variants = await service.ListVariantsAsync(includeCachePath: true);
        Assert.Equal(["model:cpu", "model:cuda"], variants.Select(variant => variant.VariantId));
        Assert.All(variants, variant => Assert.Equal(source, variant.Source));
        Assert.True(variants[0].Cached);
        Assert.Equal(@"C:\models\cpu", variants[0].CachePath);
        Assert.False(variants[1].Cached);
        Assert.Null(variants[1].CachePath);
        Assert.Equal("CUDAExecutionProvider", variants[1].ExecutionProvider);
    }

    [Fact]
    public async Task GetAsync_FallsBackToLocalCatalog()
    {
        var byom = StubModel("my-local-model", "my-local-model:1", cachedSnapshot: true);
        var publicCatalog = Substitute.For<ICatalog>();
        var localCatalog = Substitute.For<ICatalog>();
        publicCatalog.GetModelAsync("my-local-model:1", Arg.Any<CancellationToken>()).Returns((IModel?)null);
        publicCatalog.GetModelVariantAsync("my-local-model:1", Arg.Any<CancellationToken>()).Returns((IModel?)null);
        localCatalog.GetModelAsync("my-local-model:1", Arg.Any<CancellationToken>()).Returns((IModel?)null);
        localCatalog.GetModelVariantAsync("my-local-model:1", Arg.Any<CancellationToken>()).Returns(byom);
        localCatalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns([byom]);

        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, Arg.Any<CancellationToken>()).Returns(publicCatalog);
        provider.GetCatalogAsync(CatalogType.Local, Arg.Any<CancellationToken>()).Returns(localCatalog);
        var service = new ModelCatalogService(provider);

        var detail = await service.GetAsync("my-local-model:1");

        Assert.NotNull(detail);
        Assert.Equal("my-local-model:1", detail.Id);
        Assert.Equal("Local", detail.Source);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task GetAsync_ProjectsLocalFolderOnlyForLocalModels(bool local, bool cached)
    {
        using var cts = new CancellationTokenSource();
        var model = StubModel("model", "model:1", cached);
        model.GetPathAsync(cts.Token).Returns(@"C:\registered\local");
        var publicCatalog = EmptyCatalog();
        var localCatalog = EmptyCatalog();
        var catalog = local ? localCatalog : publicCatalog;
        catalog.GetModelVariantAsync(model.Id, cts.Token).Returns(model);
        catalog.GetCachedModelsAsync(cts.Token).Returns(cached ? [model] : []);
        var service = CreateService(publicCatalog, localCatalog, cts.Token);

        var detail = await service.GetAsync(model.Id, cts.Token);

        Assert.NotNull(detail);
        Assert.Equal(local ? "Local" : "Public", detail.Source);
        Assert.Equal(local ? @"C:\registered\local" : null, detail.ModelPath);
        Assert.Equal(cached, detail.Cached);
        if (local)
        {
            await model.Received(1).GetPathAsync(cts.Token);
        }
        else
        {
            await model.DidNotReceive().GetPathAsync(Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task RegisterAsync_UsesLocalCatalogAndReturnsMappedModel()
    {
        var byom = StubModel("my-local-model", "my-local-model:1", cachedSnapshot: true);
        var localCatalog = Substitute.For<ICatalog>();
        localCatalog.RegisterModelAsync(
                @"C:\models\my-local-model",
                "my-local-model:1",
                Arg.Any<ModelInfoBuilder>(),
                Arg.Any<CancellationToken?>())
            .Returns(byom);
        localCatalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns([byom]);

        var publicCatalog = EmptyCatalog();
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, Arg.Any<CancellationToken>()).Returns(publicCatalog);
        provider.GetCatalogAsync(CatalogType.Local, Arg.Any<CancellationToken>()).Returns(localCatalog);
        var service = new ModelCatalogService(provider);

        var detail = await service.RegisterAsync(
            @"C:\models\my-local-model",
            "my-local-model:1",
            new Foundry.Core.Sdk.Dtos.ModelRegistrationMetadata(
                "chat-completion",
                "My Local Model",
                "CPU",
                "CPUExecutionProvider",
                4096));

        Assert.Equal("my-local-model:1", detail.Id);
        Assert.Equal("Local", detail.Source);
        Assert.Equal(@"C:\models\my-local-model", detail.ModelPath);
        await localCatalog.Received(1).RegisterModelAsync(
            @"C:\models\my-local-model",
            "my-local-model:1",
            Arg.Any<ModelInfoBuilder>(),
            Arg.Any<CancellationToken?>());
    }

    [Fact]
    public async Task ListAsync_IncludesPublicAndLocalModels()
    {
        var publicModel = StubModel("public", "public:1", false, DeviceType.CPU, "CPUExecutionProvider");
        var localModel = StubModel("local", "local:1", true, DeviceType.CPU, "CPUExecutionProvider");
        localModel.GetPathAsync(Arg.Any<CancellationToken>()).Returns(@"C:\registered\local");
        var publicCatalog = Substitute.For<ICatalog>();
        publicCatalog.ListModelsAsync(Arg.Any<CancellationToken>()).Returns([publicModel]);
        publicCatalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns([]);
        var localCatalog = Substitute.For<ICatalog>();
        localCatalog.ListModelsAsync(Arg.Any<CancellationToken>()).Returns([localModel]);
        localCatalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns([localModel]);
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, Arg.Any<CancellationToken>()).Returns(publicCatalog);
        provider.GetCatalogAsync(CatalogType.Local, Arg.Any<CancellationToken>()).Returns(localCatalog);
        var service = new ModelCatalogService(provider);

        var models = await service.ListAsync();

        Assert.Equal(["public:1", "local:1"], models.Select(model => model.Id));
        Assert.False(models[0].Cached);
        Assert.True(models[1].Cached);
        Assert.Equal("Public", models[0].Source);
        Assert.Equal("Local", models[1].Source);
        Assert.Equal(@"C:\registered\local", models[1].CachePath);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, null)]
    [InlineData(null, false)]
    public async Task RegisterAsync_SetsOnlyProvidedCapabilityIntegers(bool? toolCalling, bool? reasoning)
    {
        var model = StubModel("local", "local:1", cachedSnapshot: true);
        var localCatalog = EmptyCatalog();
        ModelInfoBuilder? capturedMetadata = null;
        localCatalog.RegisterModelAsync(
                @"C:\models\local", model.Id, Arg.Any<ModelInfoBuilder>(), Arg.Any<CancellationToken?>())
            .Returns(call =>
            {
                capturedMetadata = call.Arg<ModelInfoBuilder>();
                return model;
            });
        var service = CreateService(EmptyCatalog(), localCatalog);

        await service.RegisterAsync(@"C:\models\local", model.Id,
            new ModelRegistrationMetadata("chat-completion",
                SupportsToolCalling: toolCalling, SupportsReasoning: reasoning));

        Assert.NotNull(capturedMetadata);
        // The SDK exposes no public getter for the registration snapshot.
        var property = typeof(ModelInfoBuilder).GetProperty("IntProperties",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(property);
        var integers = Assert.IsAssignableFrom<IReadOnlyDictionary<string, long>>(property.GetValue(capturedMetadata));
        Assert.Equal(toolCalling.HasValue, integers.ContainsKey(ModelInfoPropertyKeys.SupportsToolCalling));
        Assert.Equal(reasoning.HasValue, integers.ContainsKey(ModelInfoPropertyKeys.SupportsReasoning));
        if (toolCalling.HasValue)
        {
            Assert.Equal(toolCalling.Value ? 1L : 0L, integers[ModelInfoPropertyKeys.SupportsToolCalling]);
        }
        if (reasoning.HasValue)
        {
            Assert.Equal(reasoning.Value ? 1L : 0L, integers[ModelInfoPropertyKeys.SupportsReasoning]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListVariantsAsync_IdentifiesLocalRows(bool includeCachePath)
    {
        var publicModel = StubModel("public", "public:1", true);
        var localModel = StubModel("local", "local:1", true);
        var publicCatalog = EmptyCatalog();
        publicCatalog.ListModelsAsync(Arg.Any<CancellationToken>()).Returns([publicModel]);
        publicCatalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns([publicModel]);
        var localCatalog = EmptyCatalog();
        localCatalog.ListModelsAsync(Arg.Any<CancellationToken>()).Returns([localModel]);
        localCatalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns([localModel]);
        var service = CreateService(publicCatalog, localCatalog);

        var rows = await service.ListVariantsAsync(includeCachePath);

        Assert.Equal(["Public", "Local"], rows.Select(row => row.Source));
        Assert.All(rows, row => Assert.True(row.Cached));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListCachedAsync_IncludesBothCatalogs(bool includeCachePath)
    {
        using var cts = new CancellationTokenSource();
        var publicModel = StubModel("public", "public:1", cachedSnapshot: false);
        var localModel = StubModel("local", "local:1", cachedSnapshot: false);
        publicModel.GetPathAsync(cts.Token).Returns(@"C:\cache\public");
        localModel.GetPathAsync(cts.Token).Returns(@"C:\registered\local");
        var publicCatalog = EmptyCatalog();
        publicCatalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns([publicModel]);
        var localCatalog = EmptyCatalog();
        localCatalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns([localModel]);
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, Arg.Any<CancellationToken>()).Returns(publicCatalog);
        provider.GetCatalogAsync(CatalogType.Local, Arg.Any<CancellationToken>()).Returns(localCatalog);
        var service = new ModelCatalogService(provider);

        var models = await service.ListCachedAsync(includeCachePath, cts.Token);

        Assert.Equal(["public:1", "local:1"], models.Select(model => model.Id));
        Assert.Equal(["Public", "Local"], models.Select(model => model.Source));
        // Catalog membership is authoritative, not the stale IsCached snapshot.
        Assert.All(models, model => Assert.True(model.Cached));
        Assert.Equal(includeCachePath ? @"C:\cache\public" : null, models[0].CachePath);
        Assert.Equal(includeCachePath ? @"C:\registered\local" : null, models[1].CachePath);
        await provider.Received(1).GetCatalogAsync(CatalogType.Public, cts.Token);
        await provider.Received(1).GetCatalogAsync(CatalogType.Local, cts.Token);
        await publicCatalog.Received(1).GetCachedModelsAsync(Arg.Any<CancellationToken>());
        await publicCatalog.Received(1).GetCachedModelsAsync(cts.Token);
        await localCatalog.Received(1).GetCachedModelsAsync(Arg.Any<CancellationToken>());
        await localCatalog.Received(1).GetCachedModelsAsync(cts.Token);
        foreach (var model in new[] { publicModel, localModel })
        {
            if (includeCachePath)
            {
                await model.Received(1).GetPathAsync(Arg.Any<CancellationToken>());
                await model.Received(1).GetPathAsync(cts.Token);
            }
            else
            {
                await model.DidNotReceive().GetPathAsync(Arg.Any<CancellationToken>());
            }
        }
    }

    [Theory]
    [InlineData("public-model:1", "public-model")]
    [InlineData("public-model-generic-cpu:1", "public-model")]
    [InlineData("public-model-generic-gpu:2", "public-model")]
    [InlineData("public-model-generic-npu:0", "public-model")]
    [InlineData("public-model-GENERIC-CPU:1", "public-model-GENERIC-CPU")]
    [InlineData("public-model-generic-cpu-extra:1", "public-model-generic-cpu-extra")]
    public async Task RegisterAsync_RejectsPublicAliasCollisionBeforeLocalSideEffects(string modelId, string alias)
    {
        using var cts = new CancellationTokenSource();
        var publicModel = StubModel(alias, "public:9", false);
        var publicCatalog = EmptyCatalog();
        publicCatalog.GetModelAsync(alias, cts.Token).Returns(publicModel);
        var localCatalog = EmptyCatalog();
        var registered = StubModel(alias, modelId, true);
        localCatalog.RegisterModelAsync(Arg.Any<string>(), modelId, Arg.Any<ModelInfoBuilder>(), Arg.Any<CancellationToken?>())
            .Returns(registered);
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, cts.Token).Returns(publicCatalog);
        provider.GetCatalogAsync(CatalogType.Local, cts.Token).Returns(localCatalog);
        var service = new ModelCatalogService(provider);

        var exception = await Assert.ThrowsAsync<FoundryException>(() => service.RegisterAsync(
            @"C:\models\local", modelId, new ModelRegistrationMetadata("chat-completion"), cts.Token));

        Assert.Equal(ErrorCode.InvalidArgument, exception.ErrorCode);
        Assert.Contains(alias, exception.Message);
        Assert.Contains("Public Catalog", exception.Message);
        Assert.Contains("distinct local model name", exception.Hint);
        Assert.Empty(localCatalog.ReceivedCalls());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegisterAsync_RejectsCanonicalIdMatchingPublicAliasOrVariant(bool matchAlias)
    {
        const string modelId = "local-generic-cpu:1";
        var publicModel = StubModel("public", modelId, false);
        var publicCatalog = EmptyCatalog();
        if (matchAlias)
        {
            publicCatalog.GetModelAsync(modelId, Arg.Any<CancellationToken>()).Returns(publicModel);
        }
        else
        {
            publicCatalog.GetModelVariantAsync(modelId, Arg.Any<CancellationToken>()).Returns(publicModel);
        }
        var localCatalog = EmptyCatalog();
        var registered = StubModel("local", modelId, true);
        localCatalog.RegisterModelAsync(Arg.Any<string>(), modelId, Arg.Any<ModelInfoBuilder>(), Arg.Any<CancellationToken?>())
            .Returns(registered);
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, Arg.Any<CancellationToken>()).Returns(publicCatalog);
        provider.GetCatalogAsync(CatalogType.Local, Arg.Any<CancellationToken>()).Returns(localCatalog);
        var service = new ModelCatalogService(provider);

        var exception = await Assert.ThrowsAsync<FoundryException>(() => service.RegisterAsync(
            @"C:\models\local", modelId, new ModelRegistrationMetadata("chat-completion")));

        Assert.Equal(ErrorCode.InvalidArgument, exception.ErrorCode);
        Assert.Contains(modelId, exception.Message);
        Assert.Contains("distinct local model name", exception.Hint);
        Assert.Empty(localCatalog.ReceivedCalls());
    }

    [Fact]
    public async Task RegisterAsync_RejectsAliasMatchingPublicVersionlessVariantCaseInsensitively()
    {
        var variant = StubModel("other-alias", "PUBLIC-MODEL:7", false);
        var parent = StubModel("other-alias", variant.Id, false, variant);
        var publicCatalog = EmptyCatalog();
        publicCatalog.ListModelsAsync(Arg.Any<CancellationToken>())
            .Returns([parent]);
        var localCatalog = EmptyCatalog();
        var registered = StubModel("public-model", "public-model-generic-cpu:1", true);
        localCatalog.RegisterModelAsync(Arg.Any<string>(), registered.Id, Arg.Any<ModelInfoBuilder>(), Arg.Any<CancellationToken?>())
            .Returns(registered);
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, Arg.Any<CancellationToken>()).Returns(publicCatalog);
        provider.GetCatalogAsync(CatalogType.Local, Arg.Any<CancellationToken>()).Returns(localCatalog);
        var service = new ModelCatalogService(provider);

        var exception = await Assert.ThrowsAsync<FoundryException>(() => service.RegisterAsync(
            @"C:\models\local", "public-model-generic-cpu:1", new ModelRegistrationMetadata("chat-completion")));

        Assert.Equal(ErrorCode.InvalidArgument, exception.ErrorCode);
        Assert.Contains("distinct local model name", exception.Hint);
        Assert.Empty(localCatalog.ReceivedCalls());
    }

    [Theory]
    [InlineData("local-generic-cpu:2")]
    [InlineData("local-generic-gpu:1")]
    [InlineData("local-generic-npu:1")]
    public async Task RegisterAsync_AllowsUniqueLocalIdsUnderExistingAlias(string modelId)
    {
        var existing = StubModel("local", "local-generic-cpu:1", true);
        var registered = StubModel("local", modelId, true);
        var publicCatalog = EmptyCatalog();
        var localCatalog = EmptyCatalog();
        localCatalog.GetModelAsync("local", Arg.Any<CancellationToken>()).Returns(existing);
        localCatalog.RegisterModelAsync(@"C:\models\local", modelId, Arg.Any<ModelInfoBuilder>(), Arg.Any<CancellationToken?>())
            .Returns(registered);
        localCatalog.GetCachedModelsAsync(Arg.Any<CancellationToken>()).Returns([existing, registered]);
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, Arg.Any<CancellationToken>()).Returns(publicCatalog);
        provider.GetCatalogAsync(CatalogType.Local, Arg.Any<CancellationToken>()).Returns(localCatalog);
        var service = new ModelCatalogService(provider);

        var detail = await service.RegisterAsync(@"C:\models\local", modelId, new ModelRegistrationMetadata("chat-completion"));

        Assert.Equal(modelId, detail.Id);
        await localCatalog.Received(1).RegisterModelAsync(
            @"C:\models\local", modelId, Arg.Any<ModelInfoBuilder>(), Arg.Any<CancellationToken?>());
    }

    [Theory]
    [InlineData("alias", false)]
    [InlineData("alias", true)]
    [InlineData("model:1", false)]
    [InlineData("model:1", true)]
    [InlineData("MODEL", false)]
    [InlineData("MODEL", true)]
    public async Task Resolution_RejectsPublicAndLocalMatchesAfterRefresh(string lookup, bool resolveId)
    {
        using var cts = new CancellationTokenSource();
        var localModel = StubModel("alias", "model:1", true);
        var publicModel = StubModel("alias", "model:1", false);
        var localParent = StubModel("alias", "model:1", true, localModel);
        var publicParent = StubModel("alias", "model:1", false, publicModel);
        var publicCatalog = EmptyCatalog();
        var localCatalog = EmptyCatalog();
        localCatalog.GetModelAsync("alias", cts.Token).Returns(localModel);
        localCatalog.GetModelVariantAsync("model:1", cts.Token).Returns(localModel);
        localCatalog.ListModelsAsync(cts.Token).Returns([localParent]);
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, cts.Token).Returns(publicCatalog);
        provider.GetCatalogAsync(CatalogType.Local, cts.Token).Returns(localCatalog);
        provider.GetCatalogAsync(cts.Token).Returns(publicCatalog);
        var service = new ModelCatalogService(provider);

        Assert.Equal("model:1", await service.ResolveModelIdAsync(lookup, cts.Token));
        publicCatalog.GetModelAsync("alias", cts.Token).Returns(publicModel);
        publicCatalog.GetModelVariantAsync("model:1", cts.Token).Returns(publicModel);
        publicCatalog.ListModelsAsync(cts.Token).Returns([publicParent]);

        var exception = await Assert.ThrowsAsync<FoundryException>(async () =>
        {
            if (resolveId)
            {
                await service.ResolveModelIdAsync(lookup, cts.Token);
            }
            else
            {
                await ModelCatalogService.ResolveModelAsync(provider, lookup, cts.Token);
            }
        });

        Assert.Equal(ErrorCode.InvalidArgument, exception.ErrorCode);
        Assert.Contains(lookup, exception.Message);
        Assert.Contains("ambiguous", exception.Message);
        Assert.Contains("Public Catalog", exception.Message);
        Assert.Contains("Local Catalog", exception.Message);
        AssertRecoveryHint(exception, "model:1");
        await publicCatalog.DidNotReceive().GetCachedModelsAsync(Arg.Any<CancellationToken>());
        await localCatalog.DidNotReceive().GetCachedModelsAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CollisionRecovery_LoadedLocalModelWithSameCanonicalId_UnregistersAfterSimulatedDaemonStop()
    {
        using var cts = new CancellationTokenSource();
        const string modelId = "local-generic-cpu:2";
        const string modelPath = @"C:\registered\local";
        var localModel = StubModel("local", modelId, true);
        var publicModel = StubModel("public", modelId, true);
        var sdkModelLoaded = false;
        var localRegistered = true;
        localModel.GetPathAsync(cts.Token).Returns(modelPath);
        localModel.LoadAsync(cts.Token).Returns(_ =>
        {
            sdkModelLoaded = true;
            return Task.CompletedTask;
        });
        var publicCatalog = EmptyCatalog();
        var localCatalog = EmptyCatalog();
        localCatalog.GetModelVariantAsync(modelId, cts.Token)
            .Returns(_ => localRegistered ? localModel : null);
        localCatalog.GetCachedModelsAsync(cts.Token).Returns([localModel]);
        var loadedFailure = new FoundryLocalException("Cannot unregister a loaded model", FoundryLocalErrorCode.InvalidUsage);
        localCatalog.UnregisterModelAsync(modelId, cts.Token).Returns(_ =>
        {
            if (sdkModelLoaded)
            {
                return Task.FromException(loadedFailure);
            }

            localRegistered = false;
            return Task.CompletedTask;
        });
        var service = CreateService(publicCatalog, localCatalog, cts.Token);

        var localDetail = await service.GetAsync(modelId, cts.Token);

        Assert.NotNull(localDetail);
        Assert.Equal(modelId, localDetail.Id);
        Assert.Equal("Local", localDetail.Source);
        Assert.Equal(modelPath, localDetail.ModelPath);
        await service.LoadAsync(modelId, cts.Token);
        Assert.True(sdkModelLoaded);
        await localModel.Received(1).LoadAsync(cts.Token);

        publicCatalog.GetModelVariantAsync(modelId, cts.Token).Returns(publicModel);

        var ambiguous = await Assert.ThrowsAsync<FoundryException>(() => service.UnloadAsync(modelId, cts.Token));

        Assert.Equal(ErrorCode.InvalidArgument, ambiguous.ErrorCode);
        Assert.Contains("ambiguous", ambiguous.Message);
        AssertRecoveryHint(ambiguous, modelId);
        Assert.Contains("re-register the same folder with a distinct local model name", ambiguous.Hint);
        Assert.True(sdkModelLoaded);
        await localModel.DidNotReceive().UnloadAsync(Arg.Any<CancellationToken>());

        var loaded = await Assert.ThrowsAsync<FoundryException>(() => service.UnregisterAsync(modelId, cts.Token));

        Assert.Same(loadedFailure, loaded.InnerException);
        Assert.True(localRegistered);

        sdkModelLoaded = false;
        await service.UnregisterAsync(modelId, cts.Token);

        Assert.False(localRegistered);
        await localCatalog.Received(2).UnregisterModelAsync(modelId, cts.Token);
        Assert.Same(publicModel, await publicCatalog.GetModelVariantAsync(modelId, cts.Token));
        Assert.Equal(modelId, await service.ResolveModelIdAsync(modelId, cts.Token));
        await publicCatalog.DidNotReceive().UnregisterModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await publicCatalog.DidNotReceive().RegisterModelAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<ModelInfoBuilder>(), Arg.Any<CancellationToken?>());
        await AssertModelNotMutatedAsync(publicModel);
    }

    [Theory]
    [InlineData(FoundryLocalErrorCode.InvalidArgument)]
    [InlineData(FoundryLocalErrorCode.InvalidUsage)]
    public async Task UnregisterAsync_WhenSdkRejectsLoadedModel_ProvidesStopAndExactIdRecovery(FoundryLocalErrorCode errorCode)
    {
        var localCatalog = EmptyCatalog();
        var failure = new FoundryLocalException("Cannot unregister a loaded model", errorCode);
        localCatalog.UnregisterModelAsync("local:1", Arg.Any<CancellationToken>())
            .Returns(Task.FromException(failure));
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Local, Arg.Any<CancellationToken>()).Returns(localCatalog);
        var service = new ModelCatalogService(provider);

        var exception = await Assert.ThrowsAsync<FoundryException>(() => service.UnregisterAsync("local:1"));

        Assert.Same(failure, exception.InnerException);
        AssertRecoveryHint(exception, "local:1");
    }

    private static ModelCatalogService CreateService(
        ICatalog publicCatalog, ICatalog localCatalog, CancellationToken cancellationToken = default)
    {
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(CatalogType.Public, cancellationToken).Returns(publicCatalog);
        provider.GetCatalogAsync(CatalogType.Local, cancellationToken).Returns(localCatalog);
        return new ModelCatalogService(provider);
    }

    private static void AssertRecoveryHint(FoundryException exception, string modelId)
    {
        Assert.Contains("foundry server stop", exception.Hint);
        Assert.Contains("interrupts other active sessions", exception.Hint);
        Assert.Contains($"foundry model unregister \"{modelId}\"", exception.Hint);
        Assert.Contains("distinct local model name", exception.Hint);
    }

    private static async Task AssertModelNotMutatedAsync(IModel model)
    {
        await model.DidNotReceive().LoadAsync(Arg.Any<CancellationToken>());
        await model.DidNotReceive().UnloadAsync(Arg.Any<CancellationToken>());
        await model.DidNotReceive().RemoveFromCacheAsync(Arg.Any<CancellationToken>());
        await model.DidNotReceive().DownloadAsync(Arg.Any<Action<float>?>(), Arg.Any<CancellationToken>());
    }

    private static ICatalog EmptyCatalog()
    {
        var catalog = Substitute.For<ICatalog>();
        catalog.GetModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((IModel?)null);
        catalog.GetModelVariantAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((IModel?)null);
        return catalog;
    }

    private static IModel StubModel(string alias, string id, bool cachedSnapshot, params IModel[] variants)
        => StubModel(
            alias,
            id,
            cachedSnapshot,
            deviceType: null,
            executionProvider: null,
            variants: variants);

    private static IModel StubModel(
        string alias,
        string id,
        bool cachedSnapshot,
        DeviceType? deviceType,
        string? executionProvider,
        params IModel[] variants)
    {
        var model = Substitute.For<IModel>();
        model.Alias.Returns(alias);
        model.Id.Returns(id);
        model.Info.Returns(new ModelInfo
        {
            Id = id,
            Alias = alias,
            Name = id,
            DisplayName = id,
            ProviderType = "provider",
            Uri = "uri",
            Task = string.Empty,
            ModelType = string.Empty,
            Cached = cachedSnapshot,
            Runtime = deviceType is null || executionProvider is null
                ? null
                : new Runtime { DeviceType = deviceType.Value, ExecutionProvider = executionProvider },
        });
        model.Variants.Returns(variants);
        return model;
    }
}
