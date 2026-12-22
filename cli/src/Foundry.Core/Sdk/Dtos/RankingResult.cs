// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Core.Sdk.Dtos;

public sealed record RankingCandidate(
    int Rank,
    string Id,
    int Index,
    string Candidate,
    [property: JsonPropertyName("prob"), JsonRequired] double Probability);

public sealed record RankingResult(
    string Model,
    IReadOnlyList<RankingCandidate> Ranked);
