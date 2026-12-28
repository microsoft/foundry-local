// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk.Dtos;

/// <summary>
/// Full model record returned by <c>model info</c>.
/// </summary>
public sealed class ModelDetail
{
    public required string Alias { get; init; }
    public required string Id { get; init; }
    public required string DisplayName { get; init; }
    public string Source { get; init; } = "Public";
    public string? ModelPath { get; init; }
    public ModelType Type { get; init; }
    public DeviceKind Device { get; init; }
    public string? Publisher { get; init; }
    public string? License { get; init; }
    public string? Capabilities { get; init; }
    public int? FileSizeMb { get; init; }
    public long? ContextLength { get; init; }
    public bool? SupportsToolCalling { get; init; }
    public bool Cached { get; init; }
    public IReadOnlyList<ModelVariantInfo> Variants { get; init; } = Array.Empty<ModelVariantInfo>();
}
