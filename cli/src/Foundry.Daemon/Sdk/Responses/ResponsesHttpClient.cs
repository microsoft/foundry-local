// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Sdk.Sse;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundry.Daemon.Sdk.Responses;

/// <summary>
/// HTTP + SSE plumbing for <c>POST /v1/responses</c>. Translates our
/// IPC-friendly <see cref="ResponseInputTurn"/>s into the OpenAI
/// Responses wire shape, parses streamed events, and yields
/// <see cref="ResponseChunk"/>s — non-terminal text/refusal deltas
/// followed by exactly one terminal chunk carrying a non-null
/// <see cref="ResponseChunk.ResponseId"/>. Failures (HTTP non-2xx,
/// <c>response.failed</c>, unsupported incomplete reasons, missing terminal,
/// missing response id) throw a classified <see cref="FoundryException"/>.
/// </summary>
internal sealed class ResponsesHttpClient
{
    private const string GenerationLimitMessage =
        "The model reached the output-token limit before producing visible assistant text.";
    private const string GenerationLimitHint = "Increase --max-tokens and try again.";
    private const string IncompleteResponseMessage =
        "The model response ended incomplete before a complete result was available.";
    private const string ContextLimitMessage =
        "The model response ended incomplete before producing visible assistant text. Reduce the prompt or context, or start a fresh session and try again.";
    private const string ReportHint = "Run 'foundry report' to capture diagnostics for a bug report.";

    private readonly HttpClient _http;
    private readonly ILogger _logger;

    public ResponsesHttpClient(HttpClient http, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(http);
        _http = http;
        _logger = logger ?? NullLogger.Instance;
    }

    public async Task DeleteAsync(
        Uri webBaseUrl,
        string responseId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(webBaseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(responseId);
        cancellationToken.ThrowIfCancellationRequested();

        var escapedResponseId = Uri.EscapeDataString(responseId);
        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            new UriBuilder(webBaseUrl)
            {
                Path = $"{webBaseUrl.AbsolutePath.TrimEnd('/')}/v1/responses/{escapedResponseId}",
            }.Uri);
        using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);

        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return;
        }

        if (!response.IsSuccessStatusCode)
        {
            await ThrowForHttpErrorAsync(response, cancellationToken).ConfigureAwait(false);
        }
    }

    public async IAsyncEnumerable<ResponseChunk> StreamAsync(
        Uri webBaseUrl,
        string modelId,
        IReadOnlyList<ResponseInputTurn> input,
        string? previousResponseId,
        ChatCompletionOptions? options,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(webBaseUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentNullException.ThrowIfNull(input);
        cancellationToken.ThrowIfCancellationRequested();

        var body = BuildRequest(modelId, input, previousResponseId, options);
        var json = JsonSerializer.Serialize(body, ResponsesJsonContext.Default.ResponsesRequest);

        var endpoint = new UriBuilder(webBaseUrl)
        {
            Path = $"{webBaseUrl.AbsolutePath.TrimEnd('/')}/v1/responses",
        }.Uri;
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _http
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);

        if (!response.IsSuccessStatusCode)
        {
            await ThrowForHttpErrorAsync(response, cancellationToken).ConfigureAwait(false);
        }

        await using var ownership = new StoredResponseOwnership(
            (responseId, cleanupToken) => DeleteAsync(webBaseUrl, responseId, cleanupToken),
            _logger);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);

        var streamedText = new StringBuilder();
        var streamedRefusal = new StringBuilder();
        ResponseChunk? terminal = null;
        FoundryException? pendingTerminalException = null;
        var sawDone = false;
        var sawVisibleOutput = false;
        await foreach (var sse in SseEventReader.ReadAsync(stream, cancellationToken).ConfigureAwait(false))
        {
            if (sse.Data == "[DONE]" && sse.EventType is "" or "message")
            {
                if ((terminal is null && pendingTerminalException is null) || sawDone)
                {
                    throw new ServerException("The local Responses server returned an unexpected '[DONE]' event.");
                }
                sawDone = true;
                continue;
            }

            if (sse.EventType is "response.failed" or "response.error")
            {
                var evt = ParseEvent(sse.Data);
                ownership.Observe(evt?.Response?.Id);
                var message = evt?.Response?.Error?.Message
                    ?? evt?.Error?.Message
                    ?? "The local Responses server reported a failure.";
                throw new ServerException(message);
            }
            if (terminal is not null || pendingTerminalException is not null)
            {
                throw new ServerException(
                    $"The local Responses server returned an event '{sse.EventType}' after the terminal response.");
            }

            switch (sse.EventType)
            {
                case "response.output_text.delta":
                    {
                        var delta = ParseDelta(sse.Data);
                        if (!string.IsNullOrEmpty(delta))
                        {
                            streamedText.Append(delta);
                            sawVisibleOutput |= !string.IsNullOrWhiteSpace(delta);
                            yield return new ResponseChunk { ContentDelta = delta };
                        }
                        break;
                    }
                case "response.refusal.delta":
                    {
                        var delta = ParseDelta(sse.Data);
                        if (!string.IsNullOrEmpty(delta))
                        {
                            streamedRefusal.Append(delta);
                            sawVisibleOutput |= !string.IsNullOrWhiteSpace(delta);
                            yield return new ResponseChunk { Refusal = delta };
                        }
                        break;
                    }
                case "response.completed":
                case "response.incomplete":
                    {
                        var evt = ParseRequiredEvent(sse.EventType, sse.Data);
                        var id = evt.Response?.Id;
                        ownership.Observe(id);
                        var finalText = GetVisibleFinalText(evt.Response);
                        var finalRefusal = GetFinalRefusal(evt.Response);
                        var finishReason = GetTerminalFinishReason(
                            sse.EventType,
                            evt.Response,
                            streamedRefusal.Length > 0,
                            finalRefusal is not null);
                        if (string.IsNullOrWhiteSpace(id))
                        {
                            if (sse.EventType == "response.incomplete")
                            {
                                throw CreateIncompleteResponseException(
                                    GetIncompleteReason(evt.Response),
                                    "The response.incomplete event did not include response.id.");
                            }
                            throw new ServerException(
                                $"The local Responses server returned a '{sse.EventType}' event without a response.id.");
                        }
                        if (sse.EventType == "response.incomplete" &&
                            !sawVisibleOutput &&
                            string.IsNullOrWhiteSpace(finalText) &&
                            string.IsNullOrWhiteSpace(finalRefusal))
                        {
                            pendingTerminalException = evt.Response!.IncompleteDetails.ValueKind == JsonValueKind.Null
                                ? new FoundryException(ErrorCode.InvalidArgument, ContextLimitMessage)
                                : new FoundryException(
                                    ErrorCode.GenerationLimit,
                                    GenerationLimitMessage,
                                    GenerationLimitHint);
                            break;
                        }
                        terminal = new ResponseChunk
                        {
                            ResponseId = id,
                            ContentDelta = GetUnstreamedSuffix(finalText, streamedText),
                            Refusal = GetUnstreamedRefusalSuffix(finalRefusal, streamedRefusal),
                            FinishReason = finishReason,
                            InputTokens = evt!.Response!.Usage?.InputTokens,
                            OutputTokens = evt.Response.Usage?.OutputTokens,
                            TotalTokens = evt.Response.Usage?.TotalTokens,
                        };
                        break;
                    }
                default:
                    // response.created, response.in_progress, response.output_item.added,
                    // response.refusal.done, etc. — not needed for our streaming UX.
                    break;
            }
        }

        if (pendingTerminalException is not null)
        {
            throw pendingTerminalException;
        }
        if (terminal is null)
        {
            throw new ServerException(
                "The local Responses server stream ended without a terminal response event ('response.completed' or 'response.incomplete').");
        }
        ownership.Transfer();
        yield return terminal;
    }

    private static string GetUnstreamedSuffix(string aggregate, StringBuilder streamed)
    {
        if (streamed.Length == 0 || aggregate.Length == 0)
        {
            return aggregate;
        }

        var streamedValue = streamed.ToString();
        if (aggregate.StartsWith(streamedValue, StringComparison.Ordinal))
        {
            return aggregate[streamedValue.Length..];
        }

        if (streamedValue.StartsWith(aggregate, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        for (var overlap = Math.Min(streamedValue.Length, aggregate.Length); overlap > 0; overlap--)
        {
            if (streamedValue.AsSpan(streamedValue.Length - overlap)
                .SequenceEqual(aggregate.AsSpan(0, overlap)))
            {
                return aggregate[overlap..];
            }
        }

        return aggregate;
    }

    private static string? GetUnstreamedRefusalSuffix(
        string? aggregate,
        StringBuilder streamed)
    {
        if (aggregate is null)
        {
            return null;
        }

        var suffix = GetUnstreamedSuffix(aggregate, streamed);
        return suffix.Length == 0 ? null : suffix;
    }

    private static string? GetTerminalFinishReason(
        string eventType,
        ResponsesEventResponse? response,
        bool sawRefusalDelta,
        bool hasFinalRefusal)
    {
        if (eventType.Equals("response.incomplete", StringComparison.OrdinalIgnoreCase) ||
            response?.Status?.Equals("incomplete", StringComparison.OrdinalIgnoreCase) == true)
        {
            var reason = GetIncompleteReason(response);
            if (reason?.Equals("max_output_tokens", StringComparison.OrdinalIgnoreCase) == true ||
                reason?.Equals("max_tokens", StringComparison.OrdinalIgnoreCase) == true ||
                response?.IncompleteDetails.ValueKind == JsonValueKind.Null)
            {
                return "length";
            }

            throw CreateIncompleteResponseException(reason);
        }

        if (response?.Status?.Equals("failed", StringComparison.OrdinalIgnoreCase) == true ||
            response?.Status?.Equals("error", StringComparison.OrdinalIgnoreCase) == true)
        {
            throw new ServerException(
                response.Error?.Message ??
                "The local Responses server reported a failed terminal response.");
        }

        if (sawRefusalDelta || hasFinalRefusal)
        {
            return "refusal";
        }

        return response?.Status?.Equals("completed", StringComparison.OrdinalIgnoreCase) == true ||
               (eventType.Equals("response.completed", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(response?.Status))
            ? "stop"
            : null;
    }

    private static string GetVisibleFinalText(ResponsesEventResponse? response)
    {
        var result = new StringBuilder();
        foreach (var item in response?.Output ?? Array.Empty<ResponsesOutputItem>())
        {
            if (!string.Equals(item.Type, "message", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(item.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var content in item.Content ?? Array.Empty<ResponsesOutputContent>())
            {
                if (string.Equals(content.Type, "output_text", StringComparison.OrdinalIgnoreCase) &&
                    content.Text is not null)
                {
                    result.Append(content.Text);
                }
            }
        }

        return result.ToString();
    }

    private static string? GetFinalRefusal(ResponsesEventResponse? response)
    {
        var result = new StringBuilder();
        foreach (var item in response?.Output ?? Array.Empty<ResponsesOutputItem>())
        {
            if (!string.Equals(item.Type, "message", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(item.Role, "assistant", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var content in item.Content ?? Array.Empty<ResponsesOutputContent>())
            {
                if (string.Equals(content.Type, "refusal", StringComparison.OrdinalIgnoreCase) &&
                    content.Refusal is not null)
                {
                    result.Append(content.Refusal);
                }
            }
        }

        return result.Length == 0 ? null : result.ToString();
    }

    private static string? GetIncompleteReason(ResponsesEventResponse? response)
    {
        var details = response?.IncompleteDetails;
        return details is { ValueKind: JsonValueKind.Object } &&
            details.Value.TryGetProperty("reason", out var reasonValue) &&
            reasonValue.ValueKind == JsonValueKind.String
                ? reasonValue.GetString()
                : null;
    }

    private static FoundryException CreateIncompleteResponseException(
        string? reason,
        string? additionalDiagnostic = null)
    {
        var diagnosticReason = string.IsNullOrWhiteSpace(reason) ? "<missing>" : reason;
        var diagnostic = $"Responses incomplete reason: '{diagnosticReason}'.";
        if (!string.IsNullOrWhiteSpace(additionalDiagnostic))
        {
            diagnostic = $"{diagnostic} {additionalDiagnostic}";
        }

        return new FoundryException(
            ErrorCode.InternalError,
            IncompleteResponseMessage,
            ReportHint,
            new InvalidDataException(diagnostic));
    }

    private static string? ParseDelta(string data)
    {
        if (string.IsNullOrWhiteSpace(data))
        {
            return null;
        }
        try
        {
            var evt = JsonSerializer.Deserialize(data, ResponsesJsonContext.Default.ResponsesStreamEvent);
            return evt?.Delta;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ResponsesStreamEvent? ParseEvent(string data)
    {
        if (string.IsNullOrWhiteSpace(data))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(data, ResponsesJsonContext.Default.ResponsesStreamEvent);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ResponsesStreamEvent ParseRequiredEvent(string eventType, string data) =>
        ParseEvent(data)
        ?? throw new ServerException(
            $"The local Responses server emitted malformed terminal event '{eventType}'.");

    private static async Task ThrowForHttpErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = string.Empty;
        try
        {
            body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Body unavailable — fall back to the status line only.
        }

        var reason = ExtractErrorMessage(body) ?? body;
        var statusLine = $"{(int)response.StatusCode} {response.ReasonPhrase}".Trim();
        var detail = string.IsNullOrWhiteSpace(reason) ? statusLine : $"{statusLine}: {reason}";
        var message = $"The local Responses server returned {detail}.";
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"{message} Check the prompt, image inputs, and generation options. " +
                "For context-window errors, shorten the prompt or use fewer or smaller images.");
        }
        throw new ServerException(message);
    }

    private static string? ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }
        try
        {
            var envelope = JsonSerializer.Deserialize(body, ResponsesJsonContext.Default.ResponsesErrorEnvelope);
            var message = envelope?.Error?.Message;
            return string.IsNullOrWhiteSpace(message) ? null : message;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static ResponsesRequest BuildRequest(
        string modelId,
        IReadOnlyList<ResponseInputTurn> input,
        string? previousResponseId,
        ChatCompletionOptions? options)
    {
        var turns = new List<ResponsesRequestTurn>(input.Count);
        foreach (var turn in input)
        {
            ArgumentNullException.ThrowIfNull(turn);
            ArgumentNullException.ThrowIfNull(turn.Items);
            var role = RoleToWire(turn.Role);
            var content = new List<ResponsesRequestContent>(turn.Items.Count);
            foreach (var item in turn.Items)
            {
                ArgumentNullException.ThrowIfNull(item);
                content.Add(MapContent(item, turn.Role));
            }
            turns.Add(new ResponsesRequestTurn { Role = role, Content = content });
        }

        return new ResponsesRequest
        {
            Model = modelId,
            Input = turns,
            Stream = true,
            Store = true,
            PreviousResponseId = previousResponseId,
            MaxOutputTokens = options?.MaxTokens,
            Temperature = options?.Temperature,
        };
    }

    private static ResponsesRequestContent MapContent(ResponseInputItem item, ChatRole role) => item.Kind switch
    {
        ResponseInputItemKind.Text => MapText(item, role),
        ResponseInputItemKind.ImageBase64 => MapImage(item),
        _ => throw new FoundryException(
            ErrorCode.InvalidArgument,
            $"Unknown Responses input item kind '{item.Kind}'."),
    };

    private static ResponsesRequestContent MapText(ResponseInputItem item, ChatRole role)
    {
        if (string.IsNullOrEmpty(item.Text))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "Responses text input items must include text.");
        }
        var type = role == ChatRole.Assistant ? "output_text" : "input_text";
        return new ResponsesRequestContent { Type = type, Text = item.Text };
    }

    private static ResponsesRequestContent MapImage(ResponseInputItem item)
    {
        if (string.IsNullOrWhiteSpace(item.ImageMimeType))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "Responses image input items must include a MIME type.");
        }
        if (string.IsNullOrEmpty(item.ImageBase64))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "Responses image input items must include base64-encoded data.");
        }
        return new ResponsesRequestContent
        {
            Type = "input_image",
            ImageData = item.ImageBase64,
            MediaType = item.ImageMimeType,
        };
    }

    private static string RoleToWire(ChatRole role) => role switch
    {
        ChatRole.System => "system",
        ChatRole.User => "user",
        ChatRole.Assistant => "assistant",
        _ => throw new FoundryException(
            ErrorCode.InvalidArgument,
            $"Unsupported Responses input role '{role}'."),
    };
}
