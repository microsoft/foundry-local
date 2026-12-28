// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Sdk;

public static class EmbeddingValidation
{
    public static void ValidateInput(string aliasOrId, IReadOnlyList<string> input)
    {
        if (string.IsNullOrWhiteSpace(aliasOrId) || input is null || input.Count == 0 ||
            input.Any(string.IsNullOrWhiteSpace))
        {
            throw new FoundryException(ErrorCode.InvalidArgument,
                "An embedding model and at least one non-empty text input are required.");
        }
    }

    public static void ValidateResult(EmbeddingResult result, int inputCount)
    {
        if (result is null || string.IsNullOrWhiteSpace(result.Model) ||
            result.Embeddings is null || result.Embeddings.Count != inputCount ||
            inputCount == 0 || result.PromptTokens < 0 || result.TotalTokens < result.PromptTokens)
        {
            throw InvalidResult();
        }

        var dimensions = result.Embeddings[0]?.Length ?? 0;
        if (dimensions == 0 || result.Embeddings.Any(vector =>
                vector is null || vector.Length != dimensions || vector.Any(value => !float.IsFinite(value))))
        {
            throw InvalidResult();
        }
    }

    private static FoundryException InvalidResult() => new(
        ErrorCode.InternalError, "The embedding model returned invalid or incomplete vectors.",
        "Run 'foundry report' to capture diagnostics for a bug report.");
}
