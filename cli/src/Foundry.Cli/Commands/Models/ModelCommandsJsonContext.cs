// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Models;

/// <summary>
/// Wrapper envelope for <c>foundry model list --output json</c>. Lives in a
/// dedicated source-gen context so trim/AOT analysis stays clean and the
/// shipped wire format is decoupled from how individual DTOs serialise via
/// <see cref="SdkJsonContext"/>.
/// </summary>
public sealed class ModelListResponse
{
    public required IReadOnlyList<ModelListItem> Models { get; init; }
}

/// <summary>
/// Envelope for <c>foundry model info &lt;alias&gt; --output json</c>.
/// </summary>
public sealed class ModelInfoResponse
{
    public required ModelDetail Model { get; init; }

    /// <summary>
    /// Input modalities advertised by this model (e.g. <c>["text", "image"]</c>
    /// for vision-capable multimodal models). Omitted when only text input is
    /// supported.
    /// </summary>
    public IReadOnlyList<string>? InputModalities { get; init; }
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(ModelListResponse))]
[JsonSerializable(typeof(ModelInfoResponse))]
[JsonSerializable(typeof(ModelVariantsResponse))]
internal partial class ModelCommandsJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Envelope for <c>foundry model list --variants --output json</c>.
/// </summary>
public sealed class ModelVariantsResponse
{
    public required IReadOnlyList<ModelVariantRow> Variants { get; init; }
}
