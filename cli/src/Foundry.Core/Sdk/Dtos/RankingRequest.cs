// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;

namespace Foundry.Core.Sdk.Dtos;

public sealed record RankingRequest(
    JsonElement? Context,
    string? Question,
    IReadOnlyList<string> Answers,
    float? Temperature = null);
