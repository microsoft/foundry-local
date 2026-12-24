// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;

namespace Foundry.Core.Sdk.Dtos;

public sealed record DecisionQuestion(
    string Type,
    JsonElement? Criteria = null,
    JsonElement? Instructions = null);

public sealed record DecisionRequest(
    JsonElement? State,
    IReadOnlyDictionary<string, DecisionQuestion> Questions,
    float? Temperature = null);
