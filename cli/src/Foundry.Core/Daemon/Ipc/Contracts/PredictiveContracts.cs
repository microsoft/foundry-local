// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Daemon.Ipc.Contracts;

public sealed record RankingRankArgs(
    [property: JsonPropertyName("alias_or_id")] string AliasOrId,
    [property: JsonPropertyName("request")] RankingRequest Request);

public sealed record DecisionDecideArgs(
    [property: JsonPropertyName("alias_or_id")] string AliasOrId,
    [property: JsonPropertyName("request")] DecisionRequest Request);
