// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Daemon.Sdk;

/// <summary>Fences stateless embedding requests against model unload and shutdown.</summary>
internal sealed class EmbeddingService(
    IModelCatalogService catalog,
    IEmbeddingService backend) : IEmbeddingService, IAsyncDisposable
{
    private readonly ModelOperationRegistry _operations = new();

    public async Task<EmbeddingResult> GenerateAsync(
        string aliasOrId, IReadOnlyList<string> input, CancellationToken cancellationToken = default)
    {
        EmbeddingValidation.ValidateInput(aliasOrId, input);
        var modelId = await catalog.ResolveModelIdAsync(aliasOrId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(modelId))
        {
            throw new ModelNotFoundException(aliasOrId);
        }
        await using var operation = await _operations.RegisterAsync(modelId, cancellationToken).ConfigureAwait(false);
        var result = await backend.GenerateAsync(modelId, input, cancellationToken).ConfigureAwait(false);
        EmbeddingValidation.ValidateResult(result, input.Count);
        return result;
    }

    internal Task CloseModelAsync(string modelId, Func<CancellationToken, Task> unloadAsync, CancellationToken cancellationToken) =>
        _operations.CloseModelAsync(modelId, unloadAsync, cancellationToken);

    internal async Task CloseAllAsync(CancellationToken cancellationToken)
    {
        await _operations.BeginShutdownAsync(cancellationToken).ConfigureAwait(false);
        await _operations.DrainAllAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => _operations.DisposeAsync();
}
