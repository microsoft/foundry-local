// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk.Dtos;

/// <summary>
/// One device-optimized variant of a model. Variant ordering follows the SDK's
/// own priority — we never resort.
/// </summary>
public sealed class ModelVariantInfo
{
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public DeviceKind Device { get; init; }
    public string? ExecutionProvider { get; init; }
    public int? FileSizeMb { get; init; }
    public bool Cached { get; init; }
}
