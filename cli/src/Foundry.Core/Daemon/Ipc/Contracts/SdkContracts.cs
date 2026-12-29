// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Daemon.Ipc.Contracts;

/// <summary>
/// Args for ops that take a single alias-or-id string
/// (<c>model.info</c>, <c>model.load</c>, <c>model.unload</c>,
/// <c>cache.remove</c>).
/// </summary>
public sealed record ModelLookupArgs(
    [property: JsonPropertyName("alias_or_id")] string AliasOrId);

/// <summary>
/// Args for <c>model.download</c> (streaming op).
/// </summary>
public sealed record ModelDownloadArgs(
    [property: JsonPropertyName("alias_or_id")] string AliasOrId,
    [property: JsonPropertyName("force")] bool Force);

/// <summary>Args for <c>model.register</c>.</summary>
public sealed record ModelRegisterArgs(
    [property: JsonPropertyName("model_path")] string ModelPath,
    [property: JsonPropertyName("model_id")] string ModelId,
    [property: JsonPropertyName("metadata")] ModelRegistrationMetadata Metadata);

/// <summary>
/// Args for catalog list ops that can opt into heavier cache metadata.
/// </summary>
public sealed record CatalogListArgs(
    [property: JsonPropertyName("include_cache_path")] bool IncludeCachePath = false);

/// <summary>
/// Args for <c>chat.complete</c> (streaming op). The daemon turns each
/// streamed token into an <see cref="IpcStreamEvent"/> payload.
/// <see cref="Options"/> carries optional sampling knobs (temperature,
/// max tokens); <c>null</c> means "use the model's defaults".
/// </summary>
public sealed record ChatCompleteArgs(
    [property: JsonPropertyName("alias_or_id")] string AliasOrId,
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("messages")] IReadOnlyList<ChatMessage> Messages,
    [property: JsonPropertyName("options")] ChatCompletionOptions? Options = null,
    [property: JsonPropertyName("allow_create")] bool AllowCreate = true);

/// <summary>Args for <c>chat.close</c>.</summary>
public sealed record ChatCloseArgs(
    [property: JsonPropertyName("session_id")] string SessionId,
    [property: JsonPropertyName("wait_for_cleanup")] bool WaitForCleanup = true);

/// <summary>
/// Args for <c>responses.complete</c> (streaming op). Carries Responses-API
/// input turns (mixed text + image content) and the optional
/// <see cref="PreviousResponseId"/> used to chain multi-turn calls
/// server-side.
/// </summary>
/// <remarks>
/// Daemon framing: text/refusal deltas arrive as <see cref="IpcStreamEvent"/>
/// payloads carrying <see cref="ResponseChunk"/>; the terminal
/// <c>response.completed</c> (finish reason <c>stop</c>) or supported
/// <c>response.incomplete</c> with visible output (finish reason <c>length</c>)
/// arrives as the final <see cref="IpcResponse"/> whose <c>Result</c> is a
/// <see cref="ResponseChunk"/> with a non-empty <see cref="ResponseChunk.ResponseId"/>.
/// The terminal and usage are emitted only after validating the remaining SSE stream.
/// </remarks>
public sealed record ResponsesCompleteArgs(
    [property: JsonPropertyName("alias_or_id")] string AliasOrId,
    [property: JsonPropertyName("input")] IReadOnlyList<ResponseInputTurn> Input,
    [property: JsonPropertyName("previous_response_id")] string? PreviousResponseId = null,
    [property: JsonPropertyName("options")] ChatCompletionOptions? Options = null)
{
    [JsonPropertyName("owner_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OwnerId { get; init; }
}

public sealed record ResponsesOpenResponse([property: JsonPropertyName("owner_id")] string OwnerId);
public sealed record ResponsesCloseArgs([property: JsonPropertyName("owner_id")] string OwnerId);

/// <summary>
/// Args for <c>responses.delete</c>. The Foundry Local Responses store
/// cascades deletion from this response through every retained descendant.
/// </summary>
public sealed record ResponsesDeleteArgs(
    [property: JsonPropertyName("response_id")] string ResponseId,
    [property: JsonPropertyName("catalog_name")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CatalogName = null);
