// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk.Dtos;

/// <summary>
/// Compact projection of a model catalog entry. Used by <c>model list</c>
/// and friends; keep this struct narrow enough to render in a terminal table.
/// </summary>
public sealed class ModelListItem
{
    public required string Alias { get; init; }
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public string Source { get; init; } = "Public";
    public ModelType Type { get; init; }
    public DeviceKind Device { get; init; }

    /// <summary>
    /// Execution provider of the SDK-selected variant -
    /// e.g. <c>WebGpuExecutionProvider</c> — when the catalog reports one.
    /// Per-variant providers are exposed on <see cref="ModelVariantRow"/>.
    /// </summary>
    public string? ExecutionProvider { get; init; }

    public int? FileSizeMb { get; init; }
    public bool Cached { get; init; }
    public bool? Loaded { get; init; }
    public string? CachePath { get; init; }

    /// <summary>SPDX-style license identifier (e.g. <c>MIT</c>) — surfaced by <c>model list -v</c>.</summary>
    public string? License { get; init; }

    /// <summary>Whether the model advertises tool/function-calling support.</summary>
    public bool? SupportsToolCalling { get; init; }
}
