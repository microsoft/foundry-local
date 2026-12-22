// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Core.Sdk.Dtos;

public sealed record DecisionAnswer(
    string Type,
    double? Noul,
    string? Choice,
    double? Score,
    double? Confidence,
    IReadOnlyDictionary<string, double>? Probabilities,
    IReadOnlyDictionary<string, string>? Legend);

public sealed record DecisionUsage(
    [property: JsonPropertyName("billing_units")] long BillingUnits);

public sealed record DecisionResult(
    string Model,
    IReadOnlyDictionary<string, DecisionAnswer> Answers,
    DecisionUsage Usage);
