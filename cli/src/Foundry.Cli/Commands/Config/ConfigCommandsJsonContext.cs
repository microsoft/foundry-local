// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Cli.Commands.Config;

public sealed class ConfigShowResponse
{
    public required IReadOnlyList<ConfigSettingDto> Settings { get; init; }
}

public sealed class ConfigSettingDto
{
    public required string Key { get; init; }
    public required string Value { get; init; }
    public required bool UserSet { get; init; }
}

public sealed class ConfigMutationResponse
{
    public required bool Success { get; init; }
    public required string Message { get; init; }
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ConfigShowResponse))]
[JsonSerializable(typeof(ConfigMutationResponse))]
internal partial class ConfigCommandsJsonContext : JsonSerializerContext
{
}
