// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Core.Sdk.Dtos;

/// <summary>
/// One streamed chunk from a Responses-API call. Non-terminal chunks
/// carry <see cref="ContentDelta"/> (or <see cref="Refusal"/>); the
/// terminal chunk additionally carries <see cref="ResponseId"/>,
/// <see cref="FinishReason"/>, and the per-call token usage.
/// </summary>
/// <remarks>
/// <see cref="ContentDelta"/> uses the same null-coalescing pattern as
/// <see cref="ChatResponse.ContentDelta"/>: source-generated JSON
/// deserialization under Native AOT does not always invoke property
/// initializers, so the backing field guards consumers from
/// <see cref="System.NullReferenceException"/> on the empty terminal
/// body.
/// </remarks>
public sealed class ResponseChunk
{
    private string? _contentDelta;

    public string ContentDelta
    {
        get => _contentDelta ?? string.Empty;
        init => _contentDelta = value;
    }

    public string? FinishReason { get; init; }

    /// <summary>
    /// Populated on the terminal chunk. Required when the caller intends
    /// to chain a subsequent Responses call with
    /// <c>previous_response_id</c>.
    /// </summary>
    public string? ResponseId { get; init; }

    /// <summary>The catalog owning the stored response, carried on the terminal chunk for cleanup.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CatalogName { get; init; }

    public int? InputTokens { get; init; }
    public int? OutputTokens { get; init; }
    public int? TotalTokens { get; init; }

    /// <summary>
    /// Set when the server emitted a refusal item. Surfaced verbatim so
    /// the user sees why the model declined, instead of an empty
    /// assistant turn.
    /// </summary>
    public string? Refusal { get; init; }
}
