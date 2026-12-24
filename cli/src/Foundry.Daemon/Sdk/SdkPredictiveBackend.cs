// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.AI.Foundry.Local;
using CoreDecisionRequest = Foundry.Core.Sdk.Dtos.DecisionRequest;
using CoreDecisionResult = Foundry.Core.Sdk.Dtos.DecisionResult;
using CoreRankingRequest = Foundry.Core.Sdk.Dtos.RankingRequest;
using CoreRankingResult = Foundry.Core.Sdk.Dtos.RankingResult;
using SdkDecisionRequest = Microsoft.AI.Foundry.Local.DecisionRequest;
using SdkRankingRequest = Microsoft.AI.Foundry.Local.RankingRequest;

namespace Foundry.Daemon.Sdk;

internal sealed class SdkPredictiveBackend(ICatalogProvider catalogProvider) : IPredictiveService
{
    public Task EnsureSupportedAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public async Task<CoreRankingResult> RankAsync(
        string aliasOrId, CoreRankingRequest request, CancellationToken cancellationToken = default)
    {
        var model = await ResolveModelAsync(aliasOrId, ModelType.Ranking, cancellationToken).ConfigureAwait(false);
        await model.LoadAsync(cancellationToken).ConfigureAwait(false);
        using var session = new RankingSession(model);
        var result = await session.RankAsync(new SdkRankingRequest
        {
            Context = request.Context?.Clone(),
            Question = request.Question ?? string.Empty,
            Answers = request.Answers.ToArray(),
            Temperature = request.Temperature,
        }, cancellationToken).ConfigureAwait(false);
        return MapRankingResult(result);
    }

    internal static CoreRankingResult MapRankingResult(Microsoft.AI.Foundry.Local.RankingResult result) =>
        new(
            result.Model,
            result.Ranked.Select(candidate => new RankingCandidate(
                candidate.Rank,
                candidate.Id,
                candidate.Index,
                candidate.Candidate,
                candidate.Probability)).ToArray());

    public async Task<CoreDecisionResult> DecideAsync(
        string aliasOrId, CoreDecisionRequest request, CancellationToken cancellationToken = default)
    {
        var model = await ResolveModelAsync(aliasOrId, ModelType.Decision, cancellationToken).ConfigureAwait(false);
        await model.LoadAsync(cancellationToken).ConfigureAwait(false);
        var questions = request.Questions.ToDictionary(
            pair => pair.Key,
            pair => new Microsoft.AI.Foundry.Local.DecisionQuestion
            {
                Type = pair.Value.Type,
                Criteria = pair.Value.Criteria?.Clone(),
                Instructions = pair.Value.Instructions?.Clone(),
            },
            StringComparer.Ordinal);
        using var session = new DecisionSession(model);
        var result = await session.DecideAsync(new SdkDecisionRequest
        {
            State = request.State?.Clone(),
            Questions = questions,
            Temperature = request.Temperature,
        }, cancellationToken).ConfigureAwait(false);
        return MapDecisionResult(result);
    }

    internal static CoreDecisionResult MapDecisionResult(Microsoft.AI.Foundry.Local.DecisionResult result) =>
        new(
            result.Model,
            result.Answers.ToDictionary(
                pair => pair.Key,
                pair => new Foundry.Core.Sdk.Dtos.DecisionAnswer(
                    pair.Value.Type,
                    pair.Value.Noul,
                    pair.Value.Choice,
                    pair.Value.Score,
                    pair.Value.Confidence,
                    pair.Value.Probabilities is null
                        ? null
                        : new Dictionary<string, double>(pair.Value.Probabilities, StringComparer.Ordinal),
                    pair.Value.Legend is null
                        ? null
                        : new Dictionary<string, string>(pair.Value.Legend, StringComparer.Ordinal)),
                StringComparer.Ordinal),
            new Foundry.Core.Sdk.Dtos.DecisionUsage(result.Usage.BillingUnits));

    private async Task<IModel> ResolveModelAsync(
        string aliasOrId, ModelType expectedType, CancellationToken cancellationToken)
    {
        var resolution = await ModelCatalogService.ResolveModelAsync(
            catalogProvider, aliasOrId, cancellationToken).ConfigureAwait(false);
        var model = resolution.Model ?? throw new ModelNotFoundException(aliasOrId);
        if (ModelMapper.Classify(model.Info) != expectedType)
        {
            var label = expectedType == ModelType.Ranking ? "ranking" : "decision";
            throw new FoundryException(ErrorCode.InvalidArgument, $"'{aliasOrId}' is not a {label} model.");
        }
        return model;
    }

}
