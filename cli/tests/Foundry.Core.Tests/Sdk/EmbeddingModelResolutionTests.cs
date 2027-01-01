// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using NSubstitute;

namespace Foundry.Core.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class EmbeddingModelResolutionTests
{
    [Fact]
    public async Task ResolveAsync_DefaultProviderDiscoversSelectedDescriptorWithoutSelectingSibling()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        var detail = Detail();
        catalog.GetAsync("embedding", Arg.Any<CancellationToken>()).Returns(detail);
        catalog.GetAsync("embedding-cpu:1", Arg.Any<CancellationToken>()).Returns(detail);
        catalog.ListVariantsAsync(false, Arg.Any<CancellationToken>()).Returns(new[]
        {
            Row("embedding-cpu:1", "Vendor.Cpu"),
            Row("embedding-gpu:1", "Vendor.Gpu"),
            Row("local-cpu:1", "Vendor.Cpu", "Local"),
        });

        var selection = await EmbeddingModelResolution.ResolveAsync(catalog, "embedding");

        Assert.Same(detail, selection.Model);
        Assert.Equal("Vendor.Cpu", selection.ExecutionProvider);
        var explicitProvider = await EmbeddingModelResolution.ResolveAsync(catalog, "embedding", "vendor.cpu");
        Assert.Same(detail, explicitProvider.Model);
        Assert.Equal("Vendor.Cpu", explicitProvider.ExecutionProvider);
        await catalog.DidNotReceive().GetAsync("local-cpu:1", Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveAsync_CancellationAfterLookupStopsBeforeVariantDiscovery()
    {
        using var cts = new CancellationTokenSource();
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("embedding", cts.Token).Returns(_ =>
        {
            cts.Cancel();
            return Detail();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EmbeddingModelResolution.ResolveAsync(catalog, "embedding", cancellationToken: cts.Token));
        await catalog.DidNotReceive().ListVariantsAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ResolveAsync_ExactIdThatAlsoMatchesAliasCannotRetargetSibling()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        const string requested = "embedding-cpu:1";
        catalog.GetAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(call => new ModelDetail
        {
            Alias = requested,
            Id = (string)call[0],
            DisplayName = "Embedding",
            Type = ModelType.Embedding,
        });
        catalog.ListVariantsAsync(false, Arg.Any<CancellationToken>()).Returns(new[]
        {
            new ModelVariantRow
            {
                Alias = requested, VariantId = requested, VariantName = "CPU",
                Type = ModelType.Embedding, ExecutionProvider = "Vendor.Cpu",
            },
            new ModelVariantRow
            {
                Alias = requested, VariantId = "embedding-gpu:1", VariantName = "GPU",
                Type = ModelType.Embedding, ExecutionProvider = "Vendor.Gpu",
            },
        });

        var error = await Assert.ThrowsAsync<FoundryException>(() =>
            EmbeddingModelResolution.ResolveAsync(catalog, requested, "Vendor.Gpu"));

        Assert.Equal(ErrorCode.InvalidArgument, error.ErrorCode);
        await catalog.DidNotReceive().GetAsync("embedding-gpu:1", Arg.Any<CancellationToken>());
    }

    private static ModelDetail Detail() => new()
    {
        Alias = "embedding",
        Id = "embedding-cpu:1",
        DisplayName = "Embedding",
        Type = ModelType.Embedding,
        Cached = true,
    };

    private static ModelVariantRow Row(string id, string provider, string source = "Public") => new()
    {
        Alias = "embedding",
        VariantId = id,
        VariantName = id,
        ExecutionProvider = provider,
        Source = source,
        Type = ModelType.Embedding,
    };
}
