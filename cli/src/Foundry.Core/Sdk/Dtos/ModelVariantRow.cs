// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk.Dtos;

/// <summary>
/// Flat catalog row carrying both parent-model context (<see cref="Alias"/>,
/// <see cref="Type"/>, <see cref="License"/>) and variant-specific fields
/// (<see cref="VariantName"/>, <see cref="Device"/>, <see cref="ExecutionProvider"/>,
/// <see cref="FileSizeMb"/>, <see cref="Cached"/>). Used by
/// <c>foundry model list --variants</c> so each device-optimized variant
/// gets its own row in the table without a second catalog round-trip.
/// </summary>
public sealed class ModelVariantRow
{
    /// <summary>Parent model alias.</summary>
    public required string Alias { get; init; }
    public string Source { get; init; } = "Public";

    /// <summary>Variant display name (typically encodes device + EP).</summary>
    public required string VariantName { get; init; }

    /// <summary>Variant id — unique within the catalog.</summary>
    public required string VariantId { get; init; }

    /// <summary>Inherited from the parent model (chat / speech / embedding).</summary>
    public ModelType Type { get; init; }

    /// <summary>Variant's target device.</summary>
    public DeviceKind Device { get; init; }

    /// <summary>Variant's execution provider name (e.g. <c>WebGpuExecutionProvider</c>).</summary>
    public string? ExecutionProvider { get; init; }

    /// <summary>Variant on-disk size in megabytes (when known).</summary>
    public int? FileSizeMb { get; init; }

    /// <summary>Whether this specific variant is present in the local cache.</summary>
    public bool Cached { get; init; }

    /// <summary>Whether this specific variant is currently loaded, when known.</summary>
    public bool? Loaded { get; init; }

    /// <summary>Local model directory path when the variant is cached and the caller requested cache details.</summary>
    public string? CachePath { get; init; }

    /// <summary>Parent model's license (surfaced under <c>--verbose</c>).</summary>
    public string? License { get; init; }
}
