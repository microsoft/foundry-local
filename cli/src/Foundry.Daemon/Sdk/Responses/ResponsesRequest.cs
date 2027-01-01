// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Daemon.Sdk.Responses;

/// <summary>
/// Wire body for <c>POST /v1/responses</c>. Built per-call; serialized
/// via <see cref="ResponsesJsonContext"/> for Native AOT safety.
/// </summary>
internal sealed class ResponsesRequest
{
    [JsonPropertyName("model")] public required string Model { get; init; }
    [JsonPropertyName("input")] public required IReadOnlyList<ResponsesRequestTurn> Input { get; init; }
    [JsonPropertyName("stream")] public bool Stream { get; init; }
    [JsonPropertyName("store")] public bool Store { get; init; }
    [JsonPropertyName("previous_response_id")] public string? PreviousResponseId { get; init; }
    [JsonPropertyName("max_output_tokens")] public int? MaxOutputTokens { get; init; }
    [JsonPropertyName("temperature")] public double? Temperature { get; init; }
}

internal sealed class ResponsesRequestTurn
{
    [JsonPropertyName("type")] public string Type { get; init; } = "message";
    [JsonPropertyName("role")] public required string Role { get; init; }
    [JsonPropertyName("content")] public required IReadOnlyList<ResponsesRequestContent> Content { get; init; }
}

internal sealed class ResponsesRequestContent
{
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("text")] public string? Text { get; init; }
    [JsonPropertyName("image_data")] public string? ImageData { get; init; }
    [JsonPropertyName("media_type")] public string? MediaType { get; init; }
}
