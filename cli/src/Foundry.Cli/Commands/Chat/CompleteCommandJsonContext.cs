// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Cli.Commands.Chat;

/// <summary>
/// Source-generated JSON context for <c>complete</c>'s JSON output mode.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    WriteIndented = true)]
[JsonSerializable(typeof(CompleteCommandResponse))]
internal sealed partial class CompleteCommandJsonContext : JsonSerializerContext
{
}
