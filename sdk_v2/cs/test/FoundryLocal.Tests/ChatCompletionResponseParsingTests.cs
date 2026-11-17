// --------------------------------------------------------------------------------------------------------------------
// <copyright company="Microsoft">
//   Copyright (c) Microsoft. All rights reserved.
// </copyright>
// --------------------------------------------------------------------------------------------------------------------

namespace Microsoft.AI.Foundry.Local.Tests;

using System.Text.Json;

using Microsoft.AI.Foundry.Local.OpenAI;
using Microsoft.Extensions.Logging.Abstractions;

internal sealed class ChatCompletionResponseParsingTests
{
    [Test]
    public async Task Completion_DropsMalformedCallsAndPreservesValidFunctionAndCustomCalls()
    {
        const string response = """
            {
              "id": "chatcmpl-x",
              "object": "chat.completion",
              "created": 0,
              "model": "smollm3-3b",
              "choices": [{
                "index": 0,
                "finish_reason": "tool_calls",
                "message": {
                  "role": "assistant",
                  "content": null,
                  "tool_calls": [
                    {"type":"function","id":"a","function":{"name":"get_weather","arguments":"{}"}},
                    {"type":"function","id":"b","function":{"arguments":"null"}},
                    {"type":"custom","id":"c","custom":{"name":"lookup","input":"city"}}
                  ]
                }
              }]
            }
            """;

        var parsed = response.ToChatCompletion(NullLogger.Instance);
        var calls = parsed.Choices[0].Message.ToolCalls!;

        await Assert.That(calls.Count).IsEqualTo(2);
        await Assert.That(calls[0].FunctionCall?.Name).IsEqualTo("get_weather");
        await Assert.That(calls[1].Type).IsEqualTo("custom");
    }

    [Test]
    public async Task CompletionWithOnlyMalformedCallsRemovesToolCallsButPreservesFinishReason()
    {
        const string response = """
            {
              "id": "chatcmpl-x",
              "object": "chat.completion",
              "created": 0,
              "model": "smollm3-3b",
              "choices": [{
                "index": 0,
                "finish_reason": "tool_calls",
                "message": {
                  "role": "assistant",
                  "content": null,
                  "tool_calls": [
                    {"type":"function","id":"b","function":{"arguments":"null"}}
                  ]
                }
              }]
            }
            """;

        var sanitized = response.SanitizeMalformedToolCalls(NullLogger.Instance);
        using var document = JsonDocument.Parse(sanitized);
        var choice = document.RootElement.GetProperty("choices")[0];

        await Assert.That(choice.GetProperty("finish_reason").GetString()).IsEqualTo("tool_calls");
        await Assert.That(choice.GetProperty("message").TryGetProperty("tool_calls", out _)).IsFalse();
    }

    [Test]
    public async Task StreamingChunkWithPartialToolCallIsUnchanged()
    {
        const string chunk = """
            {
              "object": "chat.completion.chunk",
              "choices": [{
                "delta": {
                  "tool_calls": [
                    {"index":0,"type":"function","function":{"arguments":"{"}}
                  ]
                }
              }]
            }
            """;

        var sanitized = chunk.SanitizeMalformedToolCalls(NullLogger.Instance);

        await Assert.That(sanitized).IsEqualTo(chunk);
    }
}
