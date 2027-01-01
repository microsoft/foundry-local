// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Sdk;

/// <summary>Client-side embedding postprocessing, independent of SDK inference options.</summary>
public static class EmbeddingNormalization
{
    /// <summary>Returns new L2-normalized vectors using double-precision norms without modifying the input.</summary>
    public static EmbeddingResult ApplyL2(EmbeddingResult result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);
        EmbeddingValidation.ValidateResult(result, result.Embeddings?.Count ?? 0);
        var vectors = new float[result.Embeddings!.Count][];
        for (var i = 0; i < vectors.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = result.Embeddings[i];
            var sum = 0d;
            for (var j = 0; j < source.Length; j++)
            {
                if ((j & 4095) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                sum += (double)source[j] * source[j];
            }
            var norm = Math.Sqrt(sum);
            if (norm == 0)
            {
                throw new FoundryException(ErrorCode.InternalError,
                    "Cannot apply L2 normalization to an embedding vector with zero norm.");
            }
            var vector = new float[source.Length];
            for (var j = 0; j < source.Length; j++)
            {
                if ((j & 4095) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }
                vector[j] = (float)(source[j] / norm);
            }
            vectors[i] = vector;
        }
        return result with { Embeddings = vectors };
    }
}
