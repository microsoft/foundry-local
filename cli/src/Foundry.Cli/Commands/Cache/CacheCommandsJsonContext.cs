// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Cache;

public sealed class CacheListResponse
{
    public required IReadOnlyList<ModelListItem> Models { get; init; }
}

public sealed class CacheVariantListResponse
{
    public required IReadOnlyList<ModelVariantRow> Variants { get; init; }
}

public sealed class CacheLocationResponse
{
    public required string Path { get; init; }
    public required bool UserSet { get; init; }
}

public sealed class CacheMutationResponse
{
    public required bool Success { get; init; }
    public required string Message { get; init; }
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(CacheListResponse))]
[JsonSerializable(typeof(CacheVariantListResponse))]
[JsonSerializable(typeof(CacheLocationResponse))]
[JsonSerializable(typeof(CacheMutationResponse))]
internal partial class CacheCommandsJsonContext : JsonSerializerContext
{
}
