// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Sdk;
using Microsoft.AI.Foundry.Local;
using NSubstitute;

namespace Foundry.Daemon.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class SdkPredictiveBackendTests
{
    [Fact]
    public void RankingResultMappingCopiesSdkResult()
    {
        var result = SdkPredictiveBackend.MapRankingResult(new Microsoft.AI.Foundry.Local.RankingResult
        {
            Model = "clm:1",
            Ranked =
            [
                new Microsoft.AI.Foundry.Local.RankedCandidate
                {
                    Rank = 1,
                    Id = "1",
                    Index = 1,
                    Candidate = "inside",
                    Probability = 0.75,
                },
            ],
        });

        Assert.Equal("clm:1", result.Model);
        Assert.Equal(0.75, result.Ranked[0].Probability);
    }

    [Fact]
    public void DecisionResultMappingCopiesSdkDictionaries()
    {
        var probabilities = new Dictionary<string, double> { ["sales"] = 0.1, ["support"] = 0.9 };
        var result = SdkPredictiveBackend.MapDecisionResult(new Microsoft.AI.Foundry.Local.DecisionResult
        {
            Model = "kev:1",
            Answers = new Dictionary<string, Microsoft.AI.Foundry.Local.DecisionAnswer>
            {
                ["team"] = new()
                {
                    Type = "choice",
                    Choice = "support",
                    Confidence = 0.9,
                    Probabilities = probabilities,
                },
            },
            Usage = new Microsoft.AI.Foundry.Local.DecisionUsage { BillingUnits = 3 },
        });
        probabilities["support"] = 0;

        Assert.Equal("support", result.Answers["team"].Choice);
        Assert.Equal(0.9, result.Answers["team"].Probabilities!["support"]);
        Assert.Equal(3, result.Usage.BillingUnits);
    }

    [Theory]
    [InlineData("decision")]
    [InlineData("text-ranking")]
    [InlineData("typed-decision")]
    public async Task RankingUnsupportedTaskRejectedBeforeLoad(string task)
    {
        var model = Substitute.For<IModel>();
        model.Id.Returns("kev:1");
        model.Info.Returns(Info(task));
        var provider = Provider(model);

        var exception = await Assert.ThrowsAsync<FoundryException>(() =>
            new SdkPredictiveBackend(provider).RankAsync(
                "kev:1", new Foundry.Core.Sdk.Dtos.RankingRequest(null, null, ["answer"])));

        Assert.Equal(ErrorCode.InvalidArgument, exception.ErrorCode);
        await model.DidNotReceive().LoadAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CancellationTokenIsPassedToModelLoad()
    {
        var model = Substitute.For<IModel>();
        model.Id.Returns("clm:1");
        model.Info.Returns(Info("ranking"));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        model.LoadAsync(cts.Token).Returns(Task.FromCanceled(cts.Token));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new SdkPredictiveBackend(Provider(model)).RankAsync(
                "clm:1", new Foundry.Core.Sdk.Dtos.RankingRequest(null, null, ["answer"]), cts.Token));

        await model.Received(1).LoadAsync(cts.Token);
    }

    private static ModelInfo Info(string task) => new()
    {
        Id = "model:1",
        Alias = "model",
        Name = "model",
        DisplayName = "Model",
        ProviderType = "provider",
        Uri = "uri",
        Task = task,
        ModelType = task,
    };

    private static ICatalogProvider Provider(IModel model)
    {
        var catalog = Substitute.For<ICatalog>();
        catalog.GetModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(model);
        var empty = Substitute.For<ICatalog>();
        empty.GetModelAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((IModel?)null);
        empty.GetModelVariantAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((IModel?)null);
        var provider = Substitute.For<ICatalogProvider>();
        provider.GetCatalogAsync(Arg.Any<CancellationToken>()).Returns(catalog);
        provider.GetCatalogAsync(CatalogType.Public, Arg.Any<CancellationToken>()).Returns(catalog);
        provider.GetCatalogAsync(CatalogType.Local, Arg.Any<CancellationToken>()).Returns(empty);
        return provider;
    }
}
