// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Sdk;

public interface IPredictiveService
{
    /// <summary>
    /// Verifies that the backing service supports ranking and decision operations.
    /// Implementations must not silently succeed without performing or owning this
    /// capability check; the CLI calls it before model resolution for old-daemon compatibility.
    /// </summary>
    Task EnsureSupportedAsync(CancellationToken cancellationToken = default);

    Task<RankingResult> RankAsync(
        string aliasOrId,
        RankingRequest request,
        CancellationToken cancellationToken = default);

    Task<DecisionResult> DecideAsync(
        string aliasOrId,
        DecisionRequest request,
        CancellationToken cancellationToken = default);
}
