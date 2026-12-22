// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Sdk;
using NSubstitute;

namespace Foundry.Daemon.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class EmbeddingServiceTests
{
    [Fact]
    public async Task SdkBackend_RejectsWrongTaskBeforeLoading()
    {
        var model = Substitute.For<Microsoft.AI.Foundry.Local.IModel>();
        model.Id.Returns("chat-cpu:1");
        model.Alias.Returns("chat");
        model.Info.Returns(new Microsoft.AI.Foundry.Local.ModelInfo
        {
            Id = "chat-cpu:1",
            Alias = "chat",
            Name = "chat",
            DisplayName = "Chat",
            ProviderType = "provider",
            Uri = "uri",
            Task = "chat-completion",
            ModelType = "chat",
        });
        var catalog = Substitute.For<Microsoft.AI.Foundry.Local.ICatalog>();
        catalog.GetModelAsync("chat", Arg.Any<CancellationToken>()).Returns(model);
        var provider = Substitute.For<ICatalogProvider>();
        var localCatalog = EmptyCatalog();
        provider.GetCatalogAsync(Arg.Any<CancellationToken>()).Returns(catalog);
        provider.GetCatalogAsync(Microsoft.AI.Foundry.Local.CatalogType.Public, Arg.Any<CancellationToken>()).Returns(catalog);
        provider.GetCatalogAsync(Microsoft.AI.Foundry.Local.CatalogType.Local, Arg.Any<CancellationToken>()).Returns(localCatalog);

        var exception = await Assert.ThrowsAsync<FoundryException>(() =>
            new SdkEmbeddingBackend(provider).GenerateAsync("chat", ["hello"]));

        Assert.Equal(ErrorCode.InvalidArgument, exception.ErrorCode);
        await model.DidNotReceive().LoadAsync(Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false, "embedding")]
    [InlineData(false, "embedding-cpu:1")]
    [InlineData(true, "embedding")]
    [InlineData(true, "embedding-cpu:1")]
    public async Task SdkBackend_ResolvesPublicAndLocalModelsBeforeLoading(bool local, string requested)
    {
        var model = Substitute.For<Microsoft.AI.Foundry.Local.IModel>();
        model.Id.Returns("embedding-cpu:1");
        model.Info.Returns(new Microsoft.AI.Foundry.Local.ModelInfo
        {
            Id = "embedding-cpu:1",
            Alias = "embedding",
            Name = "embedding",
            DisplayName = "Embedding",
            ProviderType = "provider",
            Uri = "uri",
            Task = "embeddings",
            ModelType = "embedding",
        });
        var loadFailure = new InvalidOperationException("Model load failed.");
        using var cts = new CancellationTokenSource();
        model.LoadAsync(cts.Token).Returns(Task.FromException(loadFailure));
        var publicCatalog = EmptyCatalog();
        var localCatalog = EmptyCatalog();
        var selectedCatalog = local ? localCatalog : publicCatalog;
        selectedCatalog.GetModelAsync(requested, cts.Token).Returns(model);
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(Arg.Any<CancellationToken>()).Returns(publicCatalog);
        provider.GetCatalogAsync(Microsoft.AI.Foundry.Local.CatalogType.Public, Arg.Any<CancellationToken>()).Returns(publicCatalog);
        provider.GetCatalogAsync(Microsoft.AI.Foundry.Local.CatalogType.Local, Arg.Any<CancellationToken>()).Returns(localCatalog);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SdkEmbeddingBackend(provider).GenerateAsync(requested, ["hello"], cts.Token));

        Assert.Same(loadFailure, exception);
        await model.Received(1).LoadAsync(cts.Token);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ActiveRequest_DrainsBeforeUnloadOrShutdown(bool shutdown, bool drainThroughHost)
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ResolveModelIdAsync("alias", Arg.Any<CancellationToken>()).Returns("embedding-cpu:1");
        var backend = Substitute.For<IEmbeddingService>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<EmbeddingResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.GenerateAsync("embedding-cpu:1", Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(_ => { started.TrySetResult(); return release.Task; });
        await using var service = new EmbeddingService(catalog, backend);
        await using var audio = new AudioService(Substitute.For<IAudioBackend>());
        await using var chatSessions = new ChatSessionRegistry(Substitute.For<IChatService>());
        var host = new SdkModelLifecycleHost(catalog, chatSessions, audio, service);
        var generate = service.GenerateAsync("alias", ["hello"]);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var unloaded = false;
        var close = drainThroughHost
            ? host.DrainSessionsAsync()
            : shutdown
            ? service.CloseAllAsync(CancellationToken.None)
            : service.CloseModelAsync("embedding-cpu:1", _ => { unloaded = true; return Task.CompletedTask; }, CancellationToken.None);
        try
        {
            Assert.False(close.IsCompleted);
            Assert.False(unloaded);
        }
        finally
        {
            release.TrySetResult(new EmbeddingResult("embedding-cpu:1", [new[] { 0.25f }], 1, 1));
        }
        await Task.WhenAll(generate, close).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(!shutdown, unloaded);
        if (shutdown)
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => service.GenerateAsync("alias", ["next"]));
        }
    }

    [Fact]
    public async Task MissingModel_DoesNotCallBackend()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        var backend = Substitute.For<IEmbeddingService>();
        await using var service = new EmbeddingService(catalog, backend);

        await Assert.ThrowsAsync<ModelNotFoundException>(() => service.GenerateAsync("missing", ["hello"]));

        await backend.DidNotReceive().GenerateAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>());
    }

    private static Microsoft.AI.Foundry.Local.ICatalog EmptyCatalog()
    {
        var catalog = Substitute.For<Microsoft.AI.Foundry.Local.ICatalog>();
        catalog.GetModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((Microsoft.AI.Foundry.Local.IModel?)null);
        catalog.GetModelVariantAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((Microsoft.AI.Foundry.Local.IModel?)null);
        catalog.ListModelsAsync(Arg.Any<CancellationToken>()).Returns(new List<Microsoft.AI.Foundry.Local.IModel>());
        return catalog;
    }
}
