// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Sdk;

public interface IEmbeddingService
{
    /// <summary>Generates one embedding per input, preserving input order.</summary>
    Task<EmbeddingResult> GenerateAsync(
        string aliasOrId,
        IReadOnlyList<string> input,
        CancellationToken cancellationToken = default);
}
