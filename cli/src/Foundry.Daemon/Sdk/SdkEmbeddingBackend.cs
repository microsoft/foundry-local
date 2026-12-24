// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.AI.Foundry.Local;
using Microsoft.AI.Foundry.Local.Detail.Interop;

namespace Foundry.Daemon.Sdk;

internal sealed class SdkEmbeddingBackend(ICatalogProvider catalogProvider) : IEmbeddingService
{
    public async Task<EmbeddingResult> GenerateAsync(
        string aliasOrId, IReadOnlyList<string> input, CancellationToken cancellationToken = default)
    {
        EmbeddingValidation.ValidateInput(aliasOrId, input);
        var resolution = await ModelCatalogService.ResolveModelAsync(
            catalogProvider, aliasOrId, cancellationToken).ConfigureAwait(false);
        var model = resolution.Model ?? throw new ModelNotFoundException(aliasOrId);
        if (ModelMapper.Classify(model.Info) != ModelType.Embedding)
        {
            throw new FoundryException(ErrorCode.InvalidArgument, $"'{aliasOrId}' is not an embedding model.");
        }

        await model.LoadAsync(cancellationToken).ConfigureAwait(false);
        using var session = new EmbeddingsSession(model);
        var vectors = new List<float[]>(input.Count);
        var promptTokens = 0;
        var totalTokens = 0;
        // Separate requests bound cancellation drain to the current native forward pass.
        foreach (var text in input)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var request = new Request();
            request.AddItem(new TextItem(text));
            using var cancellation = cancellationToken.Register(static state => ((Request)state!).Cancel(), request);
            using var response = await session.ProcessRequestAsync(request, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (response.FinishReason == FinishReason.Error || response.ItemCount != 1)
            {
                throw new FoundryException(ErrorCode.InternalError, "The model failed to generate an embedding.");
            }

            using var item = response.GetItem(0);
            if (item is not TensorItem { DataType: FlTensorDataType.Float } tensor)
            {
                throw new FoundryException(ErrorCode.InternalError, "The model returned an unsupported embedding tensor.");
            }
            vectors.Add(tensor.ToArray<float>());
            var usage = response.GetUsage();
            promptTokens = checked(promptTokens + usage.PromptTokens);
            totalTokens = checked(totalTokens + usage.TotalTokens);
        }
        var result = new EmbeddingResult(model.Id, vectors, promptTokens, totalTokens);
        EmbeddingValidation.ValidateResult(result, input.Count);
        return result;
    }
}
