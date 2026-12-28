// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Predictive;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RankingRequest))]
[JsonSerializable(typeof(RankingCommandResult))]
[JsonSerializable(typeof(DecisionRequest))]
[JsonSerializable(typeof(DecisionCommandResult))]
[JsonSerializable(typeof(string))]
internal sealed partial class PredictiveCommandJsonContext : JsonSerializerContext;

/// <summary>
/// CLI ranking result item. <paramref name="Id"/> preserves the SDK/native wire
/// contract and can become an independent stable identifier; <paramref name="Index"/>
/// remains the numeric position used to map the item back to the submitted answer.
/// Current models return the decimal index as the id.
/// </summary>
internal sealed record RankingCommandCandidate(
    int Rank,
    string Id,
    int Index,
    string Candidate,
    double Probability);

internal sealed record RankingCommandResult(
    string Model,
    IReadOnlyList<RankingCommandCandidate> Ranked);

internal sealed record DecisionCommandUsage(long BillingUnits);

internal sealed record DecisionCommandResult(
    string Model,
    IReadOnlyDictionary<string, DecisionAnswer> Answers,
    DecisionCommandUsage Usage);
