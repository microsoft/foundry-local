// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Foundry.Daemon.Sdk.Responses;

/// <summary>
/// Decoded shape of streaming SSE <c>data:</c> payloads we care about.
/// One DTO covers all event types since each one only populates the
/// fields relevant to its event.
/// </summary>
internal sealed class ResponsesStreamEvent
{
    [JsonPropertyName("delta")] public string? Delta { get; init; }
    [JsonPropertyName("response")] public ResponsesEventResponse? Response { get; init; }
    [JsonPropertyName("error")] public ResponsesErrorPayload? Error { get; init; }
}

internal sealed class ResponsesEventResponse
{
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("status")] public string? Status { get; init; }
    [JsonPropertyName("usage")] public ResponsesUsage? Usage { get; init; }
    [JsonPropertyName("error")] public ResponsesErrorPayload? Error { get; init; }
    [JsonPropertyName("incomplete_details")] public JsonElement IncompleteDetails { get; init; }
    [JsonPropertyName("output")] public IReadOnlyList<ResponsesOutputItem>? Output { get; init; }
}

internal sealed class ResponsesUsage
{
    [JsonPropertyName("input_tokens")] public int? InputTokens { get; init; }
    [JsonPropertyName("output_tokens")] public int? OutputTokens { get; init; }
    [JsonPropertyName("total_tokens")] public int? TotalTokens { get; init; }
}

internal sealed class ResponsesOutputItem
{
    [JsonPropertyName("type")] public string? Type { get; init; }
    [JsonPropertyName("role")] public string? Role { get; init; }
    [JsonPropertyName("content")] public IReadOnlyList<ResponsesOutputContent>? Content { get; init; }
}

internal sealed class ResponsesOutputContent
{
    [JsonPropertyName("type")] public string? Type { get; init; }
    [JsonPropertyName("text")] public string? Text { get; init; }
    [JsonPropertyName("refusal")] public string? Refusal { get; init; }
}

/// <summary>
/// Mirrors the OpenAI error envelope (<c>{"error":{"message":"..."}}</c>)
/// used for both streamed <c>response.failed</c> events and HTTP non-2xx
/// JSON bodies.
/// </summary>
internal sealed class ResponsesErrorEnvelope
{
    [JsonPropertyName("error")] public ResponsesErrorPayload? Error { get; init; }
}

internal sealed class ResponsesErrorPayload
{
    [JsonPropertyName("message")] public string? Message { get; init; }
    [JsonPropertyName("code")] public string? Code { get; init; }
    [JsonPropertyName("type")] public string? Type { get; init; }
}
