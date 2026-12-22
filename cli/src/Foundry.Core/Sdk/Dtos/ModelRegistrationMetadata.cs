// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Core.Sdk.Dtos;

/// <summary>Caller-provided metadata for a BYOM local catalog registration.</summary>
public sealed record ModelRegistrationMetadata(
    [property: JsonPropertyName("task")] string Task,
    [property: JsonPropertyName("display_name")] string? DisplayName = null,
    [property: JsonPropertyName("device_type")] string? DeviceType = null,
    [property: JsonPropertyName("execution_provider")] string? ExecutionProvider = null,
    [property: JsonPropertyName("context_length")] int? ContextLength = null,
    [property: JsonPropertyName("supports_tool_calling")] bool? SupportsToolCalling = null,
    [property: JsonPropertyName("supports_reasoning")] bool? SupportsReasoning = null);
