// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Daemon.Sdk;

internal sealed class PredictiveService(
    IModelCatalogService catalog,
    IPredictiveService backend) : IPredictiveService, IAsyncDisposable
{
    private readonly ModelOperationRegistry _operations = new();

    public Task EnsureSupportedAsync(CancellationToken cancellationToken = default) =>
        backend.EnsureSupportedAsync(cancellationToken);

    public async Task<RankingResult> RankAsync(
        string aliasOrId, RankingRequest request, CancellationToken cancellationToken = default)
    {
        PredictiveValidation.ValidateRanking(aliasOrId, request);
        var modelId = await ResolveModelIdAsync(aliasOrId, cancellationToken).ConfigureAwait(false);
        await using var operation = await _operations.RegisterAsync(modelId, cancellationToken).ConfigureAwait(false);
        var result = await backend.RankAsync(modelId, request, cancellationToken).ConfigureAwait(false);
        PredictiveValidation.ValidateRankingResult(modelId, request, result);
        return result;
    }

    public async Task<DecisionResult> DecideAsync(
        string aliasOrId, DecisionRequest request, CancellationToken cancellationToken = default)
    {
        PredictiveValidation.ValidateDecision(aliasOrId, request);
        var modelId = await ResolveModelIdAsync(aliasOrId, cancellationToken).ConfigureAwait(false);
        await using var operation = await _operations.RegisterAsync(modelId, cancellationToken).ConfigureAwait(false);
        var result = await backend.DecideAsync(modelId, request, cancellationToken).ConfigureAwait(false);
        PredictiveValidation.ValidateDecisionResult(modelId, request, result);
        return result;
    }

    internal Task CloseModelAsync(
        string modelId, Func<CancellationToken, Task> unloadAsync, CancellationToken cancellationToken) =>
        _operations.CloseModelAsync(modelId, unloadAsync, cancellationToken);

    internal async Task CloseAllAsync(CancellationToken cancellationToken)
    {
        await _operations.BeginShutdownAsync(cancellationToken).ConfigureAwait(false);
        await _operations.DrainAllAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => _operations.DisposeAsync();

    private async Task<string> ResolveModelIdAsync(string aliasOrId, CancellationToken cancellationToken)
    {
        var modelId = await catalog.ResolveModelIdAsync(aliasOrId, cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(modelId) ? throw new ModelNotFoundException(aliasOrId) : modelId;
    }
}
