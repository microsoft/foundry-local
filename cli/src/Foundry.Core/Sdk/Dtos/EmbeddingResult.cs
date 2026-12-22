// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk.Dtos;

/// <summary>Managed copies of embedding vectors in input order.</summary>
public sealed record EmbeddingResult(
    string Model,
    IReadOnlyList<float[]> Embeddings,
    int PromptTokens,
    int TotalTokens);
