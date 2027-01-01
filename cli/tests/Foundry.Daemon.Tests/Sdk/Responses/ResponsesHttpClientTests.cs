// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Net;
using System.Text;
using System.Text.Json;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Sdk.Responses;
using Microsoft.Extensions.Logging;

namespace Foundry.Daemon.Tests.Sdk.Responses;

[Trait("Category", "Unit")]
public sealed class ResponsesHttpClientTests
{
    private static readonly Uri BaseUrl = new("http://127.0.0.1:5273");
    public static TheoryData<string[], string, string, string> TextTerminalSuffixCases { get; } = new()
    {
        { ["Hello"], "Hello", string.Empty, "Hello" },
        { ["\n"], "\nHello", "Hello", "\nHello" },
        { ["Hel", "lo "], "Hello world", "world", "Hello world" },
        { ["abc"], "cdef", "def", "abcdef" },
        { ["prefix-"], "fallback", "fallback", "prefix-fallback" },
    };

    public static TheoryData<string[], string, string?, string> RefusalTerminalSuffixCases { get; } = new()
    {
        { ["Cannot comply."], "Cannot comply.", null, "Cannot comply." },
        { ["\n"], "\nCannot", "Cannot", "\nCannot" },
        { ["Can", "not "], "Cannot comply.", "comply.", "Cannot comply." },
        { ["abc"], "cdef", "def", "abcdef" },
        { ["prefix-"], "fallback", "fallback", "prefix-fallback" },
    };

    [Theory]
    [InlineData("http://127.0.0.1:5273", "/v1/responses")]
    [InlineData("http://127.0.0.1:5273/catalogs/local", "/catalogs/local/v1/responses")]
    [InlineData("http://127.0.0.1:5273/catalogs/local/", "/catalogs/local/v1/responses")]
    [InlineData("http://127.0.0.1:5273/proxy", "/proxy/v1/responses")]
    [InlineData("http://127.0.0.1:5273/proxy/", "/proxy/v1/responses")]
    public async Task StreamAsync_PreservesBaseUrlPrefix(string baseUrl, string expectedPath)
    {
        var (client, captured) = NewClient(SseResponse(Sse(("response.completed", TerminalData))));
        var chunks = new List<ResponseChunk>();

        await foreach (var chunk in client.StreamAsync(new Uri(baseUrl), "model", UserText("hi"), null, null))
        {
            chunks.Add(chunk);
        }

        Assert.Equal(new Uri(new Uri(baseUrl).GetLeftPart(UriPartial.Authority) + expectedPath), captured.RequestUri);
        Assert.Equal(HttpMethod.Post, captured.Method);
        Assert.Equal("resp_terminal", Assert.Single(chunks).ResponseId);
    }

    [Theory]
    [InlineData("http://127.0.0.1:5273/proxy", "/proxy/v1/responses/resp%2Froot")]
    [InlineData("http://127.0.0.1:5273/proxy/catalogs/local/", "/proxy/catalogs/local/v1/responses/resp%2Froot")]
    public async Task DeleteAsync_PreservesBaseUrlPrefix(string baseUrl, string expectedPath)
    {
        var (client, captured) = NewClient(new HttpResponseMessage(HttpStatusCode.OK));

        await client.DeleteAsync(new Uri(baseUrl), "resp/root");

        Assert.Equal(HttpMethod.Delete, captured.Method);
        Assert.Equal(expectedPath, captured.RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task StreamAsync_LocalTerminalFollowedByFailure_DeletesFromGenerationBaseUrl()
    {
        var sse = Sse(
            ("response.completed", TerminalData),
            ("response.failed", "{\"response\":{\"error\":{\"message\":\"late model failure\"}}}"));
        var (client, captured) = NewClient(SseResponse(sse), new HttpResponseMessage(HttpStatusCode.OK));
        var emitted = new List<ResponseChunk>();
        var baseUrl = new Uri("http://127.0.0.1:5273/proxy/catalogs/local");

        var error = await Assert.ThrowsAsync<ServerException>(async () =>
        {
            await foreach (var chunk in client.StreamAsync(baseUrl, "model", UserText("hi"), null, null))
            {
                emitted.Add(chunk);
            }
        });

        Assert.Contains("late model failure", error.Message, StringComparison.Ordinal);
        Assert.Empty(emitted);
        Assert.Equal(2, captured.Requests.Count);
        AssertStoredPost(captured.Requests[0]);
        Assert.Equal("/proxy/catalogs/local/v1/responses", captured.Requests[0].RequestUri!.AbsolutePath);
        Assert.Equal(HttpMethod.Delete, captured.Requests[1].Method);
        Assert.Equal(
            "/proxy/catalogs/local/v1/responses/resp_terminal",
            captured.Requests[1].RequestUri!.AbsolutePath);
    }

    [Theory]
    [InlineData("response.completed")]
    [InlineData("response.incomplete")]
    public async Task Terminal_FollowedByDone_CommitsExactlyOneTerminal(string terminalType)
    {
        var sse = Sse(
            ("response.output_text.delta", "{\"delta\":\"partial\"}"),
            (terminalType, TerminalData),
            ("", "[DONE]"));
        var (client, _) = NewClient(SseResponse(sse));

        var chunks = await StreamAsync(client, UserText("hi"));

        Assert.Equal(2, chunks.Count);
        Assert.Equal("resp_terminal", chunks[1].ResponseId);
        Assert.Equal(8, chunks[1].OutputTokens);
        Assert.Equal(terminalType == "response.completed" ? "stop" : "length", chunks[1].FinishReason);
    }

    [Theory]
    [InlineData("response.completed", "response.completed")]
    [InlineData("response.completed", "response.incomplete")]
    [InlineData("response.incomplete", "response.completed")]
    [InlineData("response.incomplete", "response.incomplete")]
    [InlineData("response.incomplete", "response.output_text.delta")]
    [InlineData("response.incomplete", "response.refusal.delta")]
    [InlineData("response.completed", "response.output_text.delta")]
    [InlineData("response.completed", "response.refusal.delta")]
    [InlineData("response.incomplete", "response.created")]
    public async Task TrailingEvents_FailBeforeCommittingTerminalOrUsage(string terminalType, string trailingType)
    {
        var sse = Sse(
            ("response.output_text.delta", "{\"delta\":\"partial\"}"),
            (terminalType, TerminalData),
            (trailingType, TerminalData));
        var (client, _) = NewClient(SseResponse(sse));
        var emitted = new List<ResponseChunk>();

        await Assert.ThrowsAsync<ServerException>(async () =>
        {
            await foreach (var chunk in client.StreamAsync(BaseUrl, "model", UserText("hi"), null, null))
            {
                emitted.Add(chunk);
            }
        });

        Assert.Equal("partial", Assert.Single(emitted).ContentDelta);
        Assert.All(emitted, chunk => { Assert.Null(chunk.ResponseId); Assert.Null(chunk.OutputTokens); });
    }

    [Theory]
    [InlineData("response.completed", "response.failed")]
    [InlineData("response.completed", "response.error")]
    [InlineData("response.incomplete", "response.failed")]
    [InlineData("response.incomplete", "response.error")]
    public async Task FailureAfterTerminal_IsNotHidden(string terminalType, string failureType)
    {
        var sse = Sse(
            ("response.output_text.delta", "{\"delta\":\"partial\"}"),
            (terminalType, TerminalData),
            (failureType, "{\"response\":{\"error\":{\"message\":\"late model failure\"}}}"));
        var (client, _) = NewClient(SseResponse(sse));
        var emitted = new List<ResponseChunk>();

        var ex = await Assert.ThrowsAsync<ServerException>(async () =>
        {
            await foreach (var chunk in client.StreamAsync(BaseUrl, "model", UserText("hi"), null, null))
            {
                emitted.Add(chunk);
            }
        });

        Assert.Contains("late model failure", ex.Message, StringComparison.Ordinal);
        Assert.Equal("partial", Assert.Single(emitted).ContentDelta);
    }

    [Theory]
    [InlineData("response.failed")]
    [InlineData("response.error")]
    public async Task CompletedTerminal_FollowedByFailure_DeletesObservedStoredResponse(string failureType)
    {
        var sse = Sse(
            ("response.completed", TerminalData),
            (failureType, "{\"response\":{\"error\":{\"message\":\"late model failure\"}}}"));
        var (client, captured) = NewClient(
            SseResponse(sse),
            new HttpResponseMessage(HttpStatusCode.OK));

        var ex = await Assert.ThrowsAsync<ServerException>(() => StreamAsync(client, UserText("hi")));

        Assert.Contains("late model failure", ex.Message, StringComparison.Ordinal);
        AssertStoredResponseDeleted(captured, "resp_terminal");
    }

    [Theory]
    [InlineData("trailing_event")]
    [InlineData("duplicate_terminal")]
    [InlineData("duplicate_done")]
    public async Task CompletedTerminal_FollowedByTrailingProtocol_DeletesObservedStoredResponse(
        string trailingProtocol)
    {
        var trailing = trailingProtocol switch
        {
            "trailing_event" => Sse(("response.created", "{\"response\":{\"id\":\"resp_late\"}}")),
            "duplicate_terminal" => Sse(("response.completed", TerminalData)),
            "duplicate_done" => Sse(("", "[DONE]"), ("", "[DONE]")),
            _ => throw new ArgumentOutOfRangeException(nameof(trailingProtocol)),
        };
        var (client, captured) = NewClient(
            SseResponse(Sse(("response.completed", TerminalData)) + trailing),
            new HttpResponseMessage(HttpStatusCode.OK));

        await Assert.ThrowsAsync<ServerException>(() => StreamAsync(client, UserText("hi")));

        AssertStoredResponseDeleted(captured, "resp_terminal");
    }

    [Theory]
    [InlineData("{\"reason\":\"max_output_tokens\"}", "response.failed")]
    [InlineData("null", "response.error")]
    public async Task ZeroOutputIncomplete_FollowedByFailure_SurfacesFailure(
        string incompleteDetails,
        string failureType)
    {
        var sse = Sse(
            ("response.incomplete",
                $"{{\"response\":{{\"id\":\"resp_incomplete\",\"incomplete_details\":{incompleteDetails}}}}}"),
            (failureType, "{\"response\":{\"error\":{\"message\":\"late model failure\"}}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var ex = await Assert.ThrowsAsync<ServerException>(() => StreamAsync(client, UserText("hi")));

        Assert.Contains("late model failure", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"reason\":\"max_output_tokens\"}", ErrorCode.GenerationLimit)]
    [InlineData("null", ErrorCode.InvalidArgument)]
    public async Task ZeroOutputIncomplete_DeletesObservedStoredResponse(
        string incompleteDetails,
        ErrorCode expectedErrorCode)
    {
        var sse = Sse(
            ("response.incomplete",
                $"{{\"response\":{{\"id\":\"resp_incomplete\",\"incomplete_details\":{incompleteDetails}}}}}"),
            ("", "[DONE]"));
        var (client, captured) = NewClient(
            SseResponse(sse),
            new HttpResponseMessage(HttpStatusCode.OK));

        var ex = await Assert.ThrowsAsync<FoundryException>(() => StreamAsync(client, UserText("hi")));

        Assert.Equal(expectedErrorCode, ex.ErrorCode);
        AssertStoredResponseDeleted(captured, "resp_incomplete");
    }

    [Fact]
    public async Task CleanupFailure_PreservesExactOriginalStreamException()
    {
        var original = new IOException("original stream failure");
        var content = new TerminalThenFailureStream(
            Sse(("response.completed", TerminalData)),
            _ => new ValueTask<int>(Task.FromException<int>(original)));
        var streamResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(content),
        };
        var deleteFailure = new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("cleanup failed", Encoding.UTF8, "text/plain"),
        };
        var (client, captured) = NewClient(streamResponse, deleteFailure);

        var ex = await Assert.ThrowsAsync<IOException>(() => StreamAsync(client, UserText("hi")));

        Assert.Same(original, ex);
        AssertStoredResponseDeleted(captured, "resp_terminal");
    }

    [Fact]
    public async Task CleanupWarningFailure_PreservesExactOriginalStreamExceptionAndStack()
    {
        var original = new IOException("original stream failure");
        var content = new TerminalThenFailureStream(
            Sse(("response.completed", TerminalData)),
            _ => ThrowOriginalStreamFailure(original));
        var streamResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(content),
        };
        var deleteFailure = new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("cleanup failed", Encoding.UTF8, "text/plain"),
        };
        var logger = new ThrowingWarningLogger(original);
        var (client, captured) = NewClient(logger, streamResponse, deleteFailure);

        var ex = await Assert.ThrowsAsync<IOException>(() => StreamAsync(client, UserText("hi")));

        Assert.Same(original, ex);
        var primaryStackTrace = Assert.IsType<string>(logger.PrimaryStackTraceAtWarning);
        var propagatedStackTrace = Assert.IsType<string>(ex.StackTrace);
        Assert.StartsWith(primaryStackTrace, propagatedStackTrace);
        Assert.Contains(nameof(ThrowOriginalStreamFailure), propagatedStackTrace);
        Assert.DoesNotContain(nameof(ThrowingWarningLogger), propagatedStackTrace);
        Assert.Equal(1, logger.WarningAttempts);
        AssertStoredResponseDeleted(captured, "resp_terminal");
    }

    [Fact]
    public async Task CancellationAfterTerminalObservation_DeletesWithIndependentToken()
    {
        using var cancellation = new CancellationTokenSource();
        var content = new TerminalThenFailureStream(
            Sse(("response.completed", TerminalData)),
            _ =>
            {
                cancellation.Cancel();
                return new ValueTask<int>(Task.FromCanceled<int>(cancellation.Token));
            });
        var streamResponse = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(content),
        };
        var (client, captured) = NewClient(
            streamResponse,
            new HttpResponseMessage(HttpStatusCode.OK));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => StreamAsync(client, UserText("hi"), ct: cancellation.Token));

        Assert.True(cancellation.IsCancellationRequested);
        AssertStoredResponseDeleted(captured, "resp_terminal");
        Assert.False(captured.Requests[1].CancellationRequestedAtSend);
    }

    [Fact]
    public async Task SuccessfulTerminal_TransfersOwnershipWithoutClientDeletion()
    {
        var (client, captured) = NewClient(
            SseResponse(Sse(("response.completed", TerminalData))),
            new HttpResponseMessage(HttpStatusCode.OK));

        var terminal = Assert.Single(await StreamAsync(client, UserText("hi")));

        Assert.Equal("resp_terminal", terminal.ResponseId);
        AssertStoredPost(captured.Requests[0]);
        Assert.Single(captured.Requests);
    }

    [Theory]
    [InlineData("{\"reason\":\"max_output_tokens\"}", ErrorCode.GenerationLimit)]
    [InlineData("null", ErrorCode.InvalidArgument)]
    public async Task ZeroOutputIncomplete_FollowedByDone_ThrowsOriginalClassification(
        string incompleteDetails,
        ErrorCode expectedErrorCode)
    {
        var sse = Sse(
            ("response.incomplete",
                $"{{\"response\":{{\"id\":\"resp_incomplete\",\"incomplete_details\":{incompleteDetails}}}}}"),
            ("", "[DONE]"));
        var (client, _) = NewClient(SseResponse(sse));

        var ex = await Assert.ThrowsAsync<FoundryException>(() => StreamAsync(client, UserText("hi")));

        Assert.Equal(expectedErrorCode, ex.ErrorCode);
    }

    [Fact]
    public async Task ZeroOutputIncomplete_FollowedByNonFailureEvent_IsRejectedAsTrailing()
    {
        var sse = Sse(
            ("response.incomplete",
                "{\"response\":{\"id\":\"resp_incomplete\",\"incomplete_details\":{\"reason\":\"max_output_tokens\"}}}"),
            ("response.created", "{\"response\":{\"id\":\"resp_late\"}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var ex = await Assert.ThrowsAsync<ServerException>(() => StreamAsync(client, UserText("hi")));

        Assert.Contains("after the terminal response", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Done_BeforeTerminalOrWithTrailingOutput_Fails(bool beforeTerminal)
    {
        var sse = beforeTerminal
            ? Sse(("", "[DONE]"), ("response.completed", TerminalData))
            : Sse(("response.completed", TerminalData), ("", "[DONE]"),
                ("response.output_text.delta", "{\"delta\":\"late\"}"));
        var (client, _) = NewClient(SseResponse(sse));

        await Assert.ThrowsAsync<ServerException>(() => StreamAsync(client, UserText("hi")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Completed_AtConfiguredTokenCount_DoesNotInferOutputLimit(bool visible)
    {
        var sse = (visible ? Sse(("response.output_text.delta", "{\"delta\":\"partial\"}")) : string.Empty)
            + Sse(("response.completed",
                "{\"response\":{\"id\":\"resp_runtime\",\"status\":\"completed\",\"usage\":{\"input_tokens\":4,\"output_tokens\":8,\"total_tokens\":12}}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var chunks = await StreamAsync(client, UserText("hi"), options: new ChatCompletionOptions { MaxTokens = 8 });

        Assert.Equal("stop", chunks[^1].FinishReason);
        Assert.Equal("resp_runtime", chunks[^1].ResponseId);
        Assert.Equal(8, chunks[^1].OutputTokens);
    }

    [Theory]
    [InlineData("response.failed")]
    [InlineData("response.output_text.delta")]
    [InlineData("response.completed")]
    public async Task DoneData_DoesNotHideANamedTrailingEvent(string eventType)
    {
        var sse = Sse(("response.completed", TerminalData), (eventType, "[DONE]"));
        var (client, _) = NewClient(SseResponse(sse));

        await Assert.ThrowsAsync<ServerException>(() => StreamAsync(client, UserText("hi")));
    }

    private const string TerminalData =
        "{\"response\":{\"id\":\"resp_terminal\",\"incomplete_details\":{\"reason\":\"max_output_tokens\"},\"usage\":{\"output_tokens\":8}}}";

    [Fact]
    public async Task Happy_Path_Streams_Token_Frames_Then_Terminal_Chunk_With_Id_And_Usage()
    {
        var sse = Sse(
            ("response.output_text.delta", "{\"delta\":\"Hel\"}"),
            ("response.output_text.delta", "{\"delta\":\"lo\"}"),
            ("response.completed", "{\"response\":{\"id\":\"resp_42\",\"status\":\"completed\",\"usage\":{\"input_tokens\":7,\"output_tokens\":3,\"total_tokens\":10}}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var chunks = await StreamAsync(client, UserText("hi"));

        Assert.Equal(3, chunks.Count);
        Assert.Equal("Hel", chunks[0].ContentDelta);
        Assert.Null(chunks[0].ResponseId);
        Assert.Equal("lo", chunks[1].ContentDelta);
        Assert.Null(chunks[1].ResponseId);
        Assert.Equal("resp_42", chunks[2].ResponseId);
        Assert.Equal(7, chunks[2].InputTokens);
        Assert.Equal(3, chunks[2].OutputTokens);
        Assert.Equal(10, chunks[2].TotalTokens);
        Assert.Equal("stop", chunks[2].FinishReason);
    }

    [Fact]
    public async Task Completed_Event_Preserves_Final_Aggregate_For_Fallback()
    {
        var sse = Sse(
            ("response.completed",
                """
                {"response":{"id":"resp_42","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"output_text","text":"final answer"}]}]}}
                """));
        var (client, _) = NewClient(SseResponse(sse));

        var chunks = await StreamAsync(client, UserText("hi"));

        var terminal = Assert.Single(chunks);
        Assert.Equal("final answer", terminal.ContentDelta);
        Assert.Equal("stop", terminal.FinishReason);
    }

    [Theory]
    [MemberData(nameof(TextTerminalSuffixCases))]
    public async Task Completed_TextAggregate_EmitsOnlyUnstreamedSuffixForProtocolV1Clients(
        string[] deltas,
        string aggregate,
        string expectedTerminal,
        string expectedCombined)
    {
        var events = new List<(string Event, string Data)>();
        events.AddRange(deltas.Select(delta =>
            ("response.output_text.delta", DeltaData(delta))));
        events.Add(("response.completed", CompletedTextData(aggregate)));
        var (client, _) = NewClient(SseResponse(Sse(events.ToArray())));

        var chunks = await StreamAsync(client, UserText("hi"));

        Assert.Equal(expectedTerminal, chunks[^1].ContentDelta);
        Assert.Equal(
            expectedCombined,
            string.Concat(chunks.Select(chunk => chunk.ContentDelta)));
    }

    [Theory]
    [InlineData("")]
    [InlineData(",\"status\":\"\"")]
    [InlineData(",\"status\":\" \"")]
    public async Task Completed_Event_Without_Usable_Status_Maps_To_Stop(string statusProperty)
    {
        var sse = Sse(
            ("response.completed",
                $"{{\"response\":{{\"id\":\"resp_42\"{statusProperty}}}}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var terminal = Assert.Single(await StreamAsync(client, UserText("hi")));

        Assert.Equal("stop", terminal.FinishReason);
    }

    [Theory]
    [InlineData("max_tokens")]
    [InlineData("max_output_tokens")]
    public async Task Incomplete_Event_Maps_Output_Limit_Reasons_To_Length(string reason)
    {
        var sse = Sse(
            ("response.output_text.delta", "{\"delta\":\"partial\"}"),
            ("response.incomplete",
                $$$$"""
                {"response":{"id":"resp_42","status":"incomplete","incomplete_details":{"reason":"{{{{reason}}}}"},"usage":{"input_tokens":7,"output_tokens":3,"total_tokens":10}}}
                """));
        var (client, _) = NewClient(SseResponse(sse));

        var chunks = await StreamAsync(client, UserText("hi"));

        var terminal = chunks[^1];
        Assert.Equal("length", terminal.FinishReason);
        Assert.Equal(7, terminal.InputTokens);
        Assert.Equal(3, terminal.OutputTokens);
    }

    [Theory]
    [InlineData("content_filter")]
    [InlineData("")]
    public async Task Incomplete_Event_UnsupportedReason_FailsWithPrivateDiagnostic(string reason)
    {
        var sse = Sse(
            ("response.incomplete",
                $$$$"""{"response":{"id":"resp_42","status":"incomplete","incomplete_details":{"reason":"{{{{reason}}}}"}}}"""));
        var (client, _) = NewClient(SseResponse(sse));

        var exception = await Assert.ThrowsAsync<FoundryException>(() => StreamAsync(client, UserText("hi")));

        Assert.Equal(ErrorCode.InternalError, exception.ErrorCode);
        Assert.Contains(string.IsNullOrWhiteSpace(reason) ? "<missing>" : reason, exception.InnerException!.Message);
    }

    [Fact]
    public async Task Duplicate_Terminal_Events_Throw()
    {
        var sse = Sse(
            ("response.completed", "{\"response\":{\"id\":\"resp_1\"}}"),
            ("response.completed", "{\"response\":{\"id\":\"resp_2\"}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var exception = await Assert.ThrowsAsync<ServerException>(
            () => StreamAsync(client, UserText("hi")));

        Assert.Contains("after the terminal response", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Completed_Aggregate_Refusal_IsPreservedWithoutDelta()
    {
        var sse = Sse(
            ("response.completed",
                """
                {"response":{"id":"resp_42","status":"completed","output":[{"type":"message","role":"assistant","content":[{"type":"refusal","refusal":"Cannot comply."}]}]}}
                """));
        var (client, _) = NewClient(SseResponse(sse));

        var chunks = await StreamAsync(client, UserText("hi"));

        var terminal = Assert.Single(chunks);
        Assert.Equal("Cannot comply.", terminal.Refusal);
        Assert.Equal("refusal", terminal.FinishReason);
    }

    [Theory]
    [MemberData(nameof(RefusalTerminalSuffixCases))]
    public async Task Completed_RefusalAggregate_EmitsOnlyUnstreamedSuffixForProtocolV1Clients(
        string[] deltas,
        string aggregate,
        string? expectedTerminal,
        string expectedCombined)
    {
        var events = new List<(string Event, string Data)>();
        events.AddRange(deltas.Select(delta =>
            ("response.refusal.delta", DeltaData(delta))));
        events.Add(("response.completed", CompletedRefusalData(aggregate)));
        var (client, _) = NewClient(SseResponse(Sse(events.ToArray())));

        var chunks = await StreamAsync(client, UserText("hi"));

        Assert.Equal(expectedTerminal, chunks[^1].Refusal);
        Assert.Equal(
            expectedCombined,
            string.Concat(chunks.Select(chunk => chunk.Refusal)));
        Assert.Equal("refusal", chunks[^1].FinishReason);
    }

    [Fact]
    public async Task Refusal_Delta_Streams_As_Refusal_Chunk()
    {
        var sse = Sse(
            ("response.refusal.delta", "{\"delta\":\"I cannot\"}"),
            ("response.completed", "{\"response\":{\"id\":\"resp_1\"}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var chunks = await StreamAsync(client, UserText("hi"));

        Assert.Equal("I cannot", chunks[0].Refusal);
        Assert.Equal(string.Empty, chunks[0].ContentDelta);
    }

    [Fact]
    public async Task Response_Failed_Event_Throws_Server_Exception_With_Message()
    {
        var sse = Sse(("response.failed", "{\"response\":{\"error\":{\"message\":\"model unavailable\"}}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var ex = await Assert.ThrowsAsync<ServerException>(() => StreamAsync(client, UserText("hi")));
        Assert.Contains("model unavailable", ex.Message);
    }

    [Fact]
    public async Task Response_Error_Event_Throws_Server_Exception()
    {
        var sse = Sse(("response.error", "{\"response\":{\"error\":{\"message\":\"bad arg\"}}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var ex = await Assert.ThrowsAsync<ServerException>(() => StreamAsync(client, UserText("hi")));
        Assert.Contains("bad arg", ex.Message);
    }

    [Fact]
    public async Task Incomplete_MaxOutputTokens_WithoutVisibleOutput_ThrowsGenerationLimit()
    {
        var sse = Sse(
            ("response.output_text.delta", "{\"delta\":\" \\r\\n\"}"),
            ("response.incomplete", "{\"response\":{\"id\":\"resp_limit\",\"incomplete_details\":{\"reason\":\"max_output_tokens\"}}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var ex = await Assert.ThrowsAsync<FoundryException>(() => StreamAsync(client, UserText("hi")));

        Assert.Equal(ErrorCode.GenerationLimit, ex.ErrorCode);
        Assert.Equal(7, ex.ExitCode);
        Assert.Equal("Increase --max-tokens and try again.", ex.Hint);
        Assert.DoesNotContain("foundry server", ex.Hint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Incomplete_MaxOutputTokens_AfterVisibleOutput_ReturnsLengthTerminal()
    {
        var sse = Sse(
            ("response.output_text.delta", "{\"delta\":\"partial\"}"),
            ("response.incomplete", "{\"response\":{\"id\":\"resp_limit\",\"incomplete_details\":{\"reason\":\"max_output_tokens\"},\"usage\":{\"input_tokens\":4,\"output_tokens\":8,\"total_tokens\":12}}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var chunks = await StreamAsync(client, UserText("hi"));

        Assert.Equal(2, chunks.Count);
        Assert.Equal("partial", chunks[0].ContentDelta);
        Assert.Equal("resp_limit", chunks[1].ResponseId);
        Assert.Equal("length", chunks[1].FinishReason);
        Assert.Equal(4, chunks[1].InputTokens);
        Assert.Equal(8, chunks[1].OutputTokens);
        Assert.Equal(12, chunks[1].TotalTokens);
    }

    [Fact]
    public async Task Incomplete_NullDetails_AfterVisibleOutput_ReturnsLengthTerminal_EvenAtConfiguredMax()
    {
        var sse = Sse(
            ("response.output_text.delta", "{\"delta\":\"partial\"}"),
            ("response.incomplete", "{\"response\":{\"id\":\"resp_context\",\"incomplete_details\":null,\"usage\":{\"input_tokens\":24,\"output_tokens\":8,\"total_tokens\":32}}}"));
        var (client, _) = NewClient(SseResponse(sse));
        var options = new ChatCompletionOptions { MaxTokens = 8 };

        var chunks = await StreamAsync(client, UserText("hi"), options: options);

        Assert.Equal(2, chunks.Count);
        Assert.Equal("partial", chunks[0].ContentDelta);
        Assert.Equal("resp_context", chunks[1].ResponseId);
        Assert.Equal("length", chunks[1].FinishReason);
        Assert.Equal(24, chunks[1].InputTokens);
        Assert.Equal(8, chunks[1].OutputTokens);
        Assert.Equal(32, chunks[1].TotalTokens);
    }

    [Fact]
    public async Task Incomplete_NullDetails_WithoutVisibleOutput_ThrowsContextExhaustionGuidance()
    {
        var sse = Sse(
            ("response.output_text.delta", "{\"delta\":\" \\r\\n\"}"),
            ("response.incomplete", "{\"response\":{\"id\":\"resp_context\",\"incomplete_details\":null,\"usage\":{\"input_tokens\":24,\"output_tokens\":8,\"total_tokens\":32}}}"));
        var (client, _) = NewClient(SseResponse(sse));
        var options = new ChatCompletionOptions { MaxTokens = 8 };

        var ex = await Assert.ThrowsAsync<FoundryException>(
            () => StreamAsync(client, UserText("hi"), options: options));

        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Equal(2, ex.ExitCode);
        Assert.Equal(
            "The model response ended incomplete before producing visible assistant text. Reduce the prompt or context, or start a fresh session and try again.",
            ex.Message);
        Assert.DoesNotContain("output-token", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--max-tokens", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry report", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Incomplete_MissingDetails_FailsSafe()
    {
        var sse = Sse(("response.incomplete", "{\"response\":{\"id\":\"resp_incomplete\"}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var ex = await Assert.ThrowsAsync<FoundryException>(() => StreamAsync(client, UserText("hi")));

        Assert.Equal(ErrorCode.InternalError, ex.ErrorCode);
        Assert.Equal("Run 'foundry report' to capture diagnostics for a bug report.", ex.Hint);
    }

    [Fact]
    public async Task Incomplete_NullDetails_WithVisibleOutput_ButMissingId_FailsSafe()
    {
        var sse = Sse(
            ("response.output_text.delta", "{\"delta\":\"partial\"}"),
            ("response.incomplete", "{\"response\":{\"incomplete_details\":null}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var ex = await Assert.ThrowsAsync<FoundryException>(() => StreamAsync(client, UserText("hi")));

        Assert.Equal(ErrorCode.InternalError, ex.ErrorCode);
        Assert.Contains("response.id", ex.InnerException!.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"reason\":\"max_output_tokens\"}", null)]
    [InlineData("{\"reason\":\"max_output_tokens\"}", "")]
    [InlineData("null", null)]
    [InlineData("null", "")]
    public async Task Incomplete_WithoutVisibleOutput_AndMissingOrEmptyId_FailsSafe(
        string details, string? id)
    {
        var idProperty = id is null ? string.Empty : "\"id\":\"\",";
        var sse = Sse(
            ("response.output_text.delta", "{\"delta\":\" \\r\\n\"}"),
            ("response.incomplete", $"{{\"response\":{{{idProperty}\"incomplete_details\":{details}}}}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var ex = await Assert.ThrowsAsync<FoundryException>(() => StreamAsync(client, UserText("hi")));

        Assert.Equal(ErrorCode.InternalError, ex.ErrorCode);
        Assert.Equal(1, ex.ExitCode);
        Assert.Contains("response.id", ex.InnerException!.Message, StringComparison.Ordinal);
        Assert.Contains("foundry report", ex.Hint!, StringComparison.Ordinal);
        Assert.DoesNotContain("--max-tokens", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("--max-tokens", ex.Hint!, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("content_filter")]
    [InlineData("future_reason")]
    [InlineData(null)]
    public async Task Incomplete_OtherReason_FailsSafeWithPrivateDiagnostic(string? reason)
    {
        var details = reason is null
            ? "{}"
            : $"{{\"reason\":\"{reason}\"}}";
        var sse = Sse(
            ("response.incomplete", $"{{\"response\":{{\"id\":\"resp_incomplete\",\"incomplete_details\":{details}}}}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var ex = await Assert.ThrowsAsync<FoundryException>(() => StreamAsync(client, UserText("hi")));

        Assert.Equal(ErrorCode.InternalError, ex.ErrorCode);
        Assert.Equal(1, ex.ExitCode);
        Assert.Equal("The model response ended incomplete before a complete result was available.", ex.Message);
        Assert.Equal("Run 'foundry report' to capture diagnostics for a bug report.", ex.Hint);
        Assert.DoesNotContain("foundry server", ex.Hint, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(ex.InnerException);
        Assert.Contains(reason ?? "<missing>", ex.InnerException!.Message, StringComparison.Ordinal);
        if (reason is not null)
        {
            Assert.DoesNotContain(reason, ex.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task Http_BadRequest_With_Json_Body_Throws_InvalidArgument_With_Reason()
    {
        var body = "{\"error\":{\"message\":\"Invalid model id\"}}";
        var response = new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
        var (client, _) = NewClient(response);

        var ex = await Assert.ThrowsAsync<FoundryException>(() => StreamAsync(client, UserText("hi")));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Equal(2, ex.ExitCode);
        Assert.Contains("Invalid model id", ex.Message);
        Assert.Contains("400", ex.Message);
    }

    [Fact]
    public async Task Http_Non_Success_With_Plain_Text_Body_Throws_Server_Exception_With_Body()
    {
        var response = new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("internal boom", Encoding.UTF8, "text/plain"),
        };
        var (client, _) = NewClient(response);

        var ex = await Assert.ThrowsAsync<ServerException>(() => StreamAsync(client, UserText("hi")));
        Assert.Contains("internal boom", ex.Message);
        Assert.Contains("500", ex.Message);
    }

    [Fact]
    public async Task DeleteAsync_Sends_Delete_For_Escaped_Response_Id()
    {
        var (client, captured) = NewClient(new HttpResponseMessage(HttpStatusCode.OK));

        await client.DeleteAsync(BaseUrl, "resp/root");

        Assert.Equal(HttpMethod.Delete, captured.Method);
        Assert.Equal(new Uri(BaseUrl, "/v1/responses/resp%2Froot"), captured.RequestUri);
        Assert.Null(captured.RequestBody);
    }

    [Fact]
    public async Task DeleteAsync_ResponseAlreadyAbsent_CompletesSuccessfully()
    {
        var (client, _) = NewClient(new HttpResponseMessage(HttpStatusCode.NotFound));

        await client.DeleteAsync(BaseUrl, "resp_missing");
    }

    [Fact]
    public async Task DeleteAsync_ServerFailure_ThrowsServerException()
    {
        var response = new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent("delete failed", Encoding.UTF8, "text/plain"),
        };
        var (client, _) = NewClient(response);

        var ex = await Assert.ThrowsAsync<ServerException>(
            () => client.DeleteAsync(BaseUrl, "resp_root"));

        Assert.Contains("delete failed", ex.Message);
    }

    [Fact]
    public async Task Stream_Ends_Without_Completed_Event_Throws_Server_Exception()
    {
        var sse = Sse(("response.output_text.delta", "{\"delta\":\"hi\"}"));
        var (client, _) = NewClient(SseResponse(sse));

        var ex = await Assert.ThrowsAsync<ServerException>(() => StreamAsync(client, UserText("hi")));
        Assert.Contains("ended", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Completed_Event_Without_Response_Id_Throws_Server_Exception()
    {
        var sse = Sse(("response.completed", "{\"response\":{\"usage\":{\"input_tokens\":1}}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var ex = await Assert.ThrowsAsync<ServerException>(() => StreamAsync(client, UserText("hi")));
        Assert.Contains("response.id", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Request_Body_Includes_Model_Stream_True_Store_True()
    {
        var sse = Sse(("response.completed", "{\"response\":{\"id\":\"r\"}}"));
        var (client, captured) = NewClient(SseResponse(sse));

        await StreamAsync(client, UserText("hi"), modelId: "qwen2.5");

        var doc = JsonDocument.Parse(captured.RequestBody!);
        Assert.Equal("qwen2.5", doc.RootElement.GetProperty("model").GetString());
        Assert.True(doc.RootElement.GetProperty("stream").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("store").GetBoolean());
    }

    [Fact]
    public async Task Request_Body_Includes_Previous_Response_Id_When_Provided()
    {
        var sse = Sse(("response.completed", "{\"response\":{\"id\":\"r2\"}}"));
        var (client, captured) = NewClient(SseResponse(sse));

        await StreamAsync(client, UserText("hi"), previousResponseId: "resp_prev");

        var doc = JsonDocument.Parse(captured.RequestBody!);
        Assert.Equal("resp_prev", doc.RootElement.GetProperty("previous_response_id").GetString());
    }

    [Fact]
    public async Task Request_Body_Omits_Previous_Response_Id_When_Null()
    {
        var sse = Sse(("response.completed", "{\"response\":{\"id\":\"r\"}}"));
        var (client, captured) = NewClient(SseResponse(sse));

        await StreamAsync(client, UserText("hi"));

        var doc = JsonDocument.Parse(captured.RequestBody!);
        Assert.False(doc.RootElement.TryGetProperty("previous_response_id", out _));
    }

    [Fact]
    public async Task Request_Body_Includes_Max_Output_Tokens_And_Temperature_When_Provided()
    {
        var sse = Sse(("response.completed", "{\"response\":{\"id\":\"r\"}}"));
        var (client, captured) = NewClient(SseResponse(sse));

        var opts = new ChatCompletionOptions { MaxTokens = 512, Temperature = 0.25 };
        await StreamAsync(client, UserText("hi"), options: opts);

        var doc = JsonDocument.Parse(captured.RequestBody!);
        Assert.Equal(512, doc.RootElement.GetProperty("max_output_tokens").GetInt32());
        Assert.Equal(0.25, doc.RootElement.GetProperty("temperature").GetDouble());
    }

    [Fact]
    public async Task Request_Body_Sends_Image_Items_As_Input_Image_With_Data_And_Media_Type()
    {
        var sse = Sse(("response.completed", "{\"response\":{\"id\":\"r\"}}"));
        var (client, captured) = NewClient(SseResponse(sse));

        var input = new[]
        {
            new ResponseInputTurn
            {
                Role = ChatRole.User,
                Items = new[]
                {
                    new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "describe" },
                    new ResponseInputItem
                    {
                        Kind = ResponseInputItemKind.ImageBase64,
                        ImageMimeType = "image/png",
                        ImageBase64 = "AAAA",
                    },
                },
            },
        };

        await StreamAsync(client, input);

        var doc = JsonDocument.Parse(captured.RequestBody!);
        var turn = doc.RootElement.GetProperty("input")[0];
        Assert.Equal("message", turn.GetProperty("type").GetString());
        var content = turn.GetProperty("content");
        Assert.Equal("input_text", content[0].GetProperty("type").GetString());
        Assert.Equal("describe", content[0].GetProperty("text").GetString());
        Assert.Equal("input_image", content[1].GetProperty("type").GetString());
        Assert.Equal("AAAA", content[1].GetProperty("image_data").GetString());
        Assert.Equal("image/png", content[1].GetProperty("media_type").GetString());
        Assert.False(content[1].TryGetProperty("image_url", out _));
    }

    [Fact]
    public async Task Request_Body_Maps_Assistant_Role_Text_As_Output_Text()
    {
        var sse = Sse(("response.completed", "{\"response\":{\"id\":\"r\"}}"));
        var (client, captured) = NewClient(SseResponse(sse));

        var input = new[]
        {
            new ResponseInputTurn
            {
                Role = ChatRole.Assistant,
                Items = new[] { new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "prior reply" } },
            },
            new ResponseInputTurn
            {
                Role = ChatRole.User,
                Items = new[] { new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "next" } },
            },
        };

        await StreamAsync(client, input);

        var doc = JsonDocument.Parse(captured.RequestBody!);
        var turns = doc.RootElement.GetProperty("input");
        Assert.Equal("message", turns[0].GetProperty("type").GetString());
        Assert.Equal("assistant", turns[0].GetProperty("role").GetString());
        Assert.Equal("output_text", turns[0].GetProperty("content")[0].GetProperty("type").GetString());
        Assert.Equal("message", turns[1].GetProperty("type").GetString());
        Assert.Equal("user", turns[1].GetProperty("role").GetString());
        Assert.Equal("input_text", turns[1].GetProperty("content")[0].GetProperty("type").GetString());
    }

    [Fact]
    public async Task Request_Headers_Include_Accept_Event_Stream()
    {
        var sse = Sse(("response.completed", "{\"response\":{\"id\":\"r\"}}"));
        var (client, captured) = NewClient(SseResponse(sse));

        await StreamAsync(client, UserText("hi"));

        Assert.Contains(captured.AcceptHeaders, h => h.Contains("text/event-stream"));
        Assert.Equal(new Uri(BaseUrl, "/v1/responses"), captured.RequestUri);
        Assert.Equal(HttpMethod.Post, captured.Method);
    }

    [Fact]
    public async Task Done_Sentinel_AfterTerminal_Accepted()
    {
        var sse = "event: response.completed\ndata: {\"response\":{\"id\":\"r\"}}\n\ndata: [DONE]\n\n";
        var (client, _) = NewClient(SseResponse(sse));

        var chunks = await StreamAsync(client, UserText("hi"));

        var terminal = Assert.Single(chunks);
        Assert.Equal("r", terminal.ResponseId);
        Assert.Equal("stop", terminal.FinishReason);
    }

    [Fact]
    public async Task Unknown_Event_Types_Are_Ignored()
    {
        var sse = Sse(
            ("response.created", "{\"response\":{\"id\":\"x\"}}"),
            ("response.in_progress", "{}"),
            ("response.output_text.delta", "{\"delta\":\"hi\"}"),
            ("response.completed", "{\"response\":{\"id\":\"r\"}}"));
        var (client, _) = NewClient(SseResponse(sse));

        var chunks = await StreamAsync(client, UserText("hi"));

        Assert.Equal(2, chunks.Count);
        Assert.Equal("hi", chunks[0].ContentDelta);
        Assert.Equal("r", chunks[1].ResponseId);
    }

    [Theory]
    [InlineData(ChatRole.Tool)]
    public async Task Unsupported_Role_Rejected_Before_Posting(ChatRole role)
    {
        var (client, captured) = NewClient(SseResponse(string.Empty));
        var input = new[]
        {
            new ResponseInputTurn { Role = role, Items = new[] { new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "x" } } },
        };

        await Assert.ThrowsAsync<FoundryException>(() => StreamAsync(client, input));
        Assert.Null(captured.RequestBody);
    }

    [Fact]
    public async Task Text_Item_Missing_Text_Rejected()
    {
        var (client, captured) = NewClient(SseResponse(string.Empty));
        var input = new[]
        {
            new ResponseInputTurn
            {
                Role = ChatRole.User,
                Items = new[] { new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = null } },
            },
        };

        await Assert.ThrowsAsync<FoundryException>(() => StreamAsync(client, input));
        Assert.Null(captured.RequestBody);
    }

    [Fact]
    public async Task Image_Item_Missing_Mime_Rejected()
    {
        var (client, captured) = NewClient(SseResponse(string.Empty));
        var input = new[]
        {
            new ResponseInputTurn
            {
                Role = ChatRole.User,
                Items = new[]
                {
                    new ResponseInputItem { Kind = ResponseInputItemKind.ImageBase64, ImageMimeType = null, ImageBase64 = "AAAA" },
                },
            },
        };

        await Assert.ThrowsAsync<FoundryException>(() => StreamAsync(client, input));
        Assert.Null(captured.RequestBody);
    }

    [Fact]
    public async Task Image_Item_Missing_Base64_Rejected()
    {
        var (client, captured) = NewClient(SseResponse(string.Empty));
        var input = new[]
        {
            new ResponseInputTurn
            {
                Role = ChatRole.User,
                Items = new[]
                {
                    new ResponseInputItem { Kind = ResponseInputItemKind.ImageBase64, ImageMimeType = "image/png", ImageBase64 = null },
                },
            },
        };

        await Assert.ThrowsAsync<FoundryException>(() => StreamAsync(client, input));
        Assert.Null(captured.RequestBody);
    }

    [Fact]
    public async Task Cancellation_Before_Send_Aborts_Without_Posting()
    {
        var (client, captured) = NewClient(SseResponse(string.Empty));
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => StreamAsync(client, UserText("hi"), ct: cts.Token));
        Assert.Null(captured.RequestBody);
    }

    // ---- helpers -----------------------------------------------------------

    private static (ResponsesHttpClient client, CapturingHandler captured) NewClient(
        params HttpResponseMessage[] responses)
    {
        var handler = new CapturingHandler(responses);
        var http = new HttpClient(handler);
        return (new ResponsesHttpClient(http), handler);
    }

    private static (ResponsesHttpClient client, CapturingHandler captured) NewClient(
        ILogger logger,
        params HttpResponseMessage[] responses)
    {
        var handler = new CapturingHandler(responses);
        var http = new HttpClient(handler);
        return (new ResponsesHttpClient(http, logger), handler);
    }

    private static HttpResponseMessage SseResponse(string body) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
        };

    private static string DeltaData(string delta) =>
        $"{{\"delta\":{JsonSerializer.Serialize(delta)}}}";

    private static string CompletedTextData(string text) =>
        "{\"response\":{\"id\":\"resp_42\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"output_text\",\"text\":" +
        JsonSerializer.Serialize(text) +
        "}]}]}}";

    private static string CompletedRefusalData(string refusal) =>
        "{\"response\":{\"id\":\"resp_42\",\"status\":\"completed\",\"output\":[{\"type\":\"message\",\"role\":\"assistant\",\"content\":[{\"type\":\"refusal\",\"refusal\":" +
        JsonSerializer.Serialize(refusal) +
        "}]}]}}";

    private static string Sse(params (string Event, string Data)[] events)
    {
        var sb = new StringBuilder();
        foreach (var (evt, data) in events)
        {
            sb.Append("event: ").Append(evt).Append('\n')
              .Append("data: ").Append(data).Append('\n')
              .Append('\n');
        }
        return sb.ToString();
    }

    private static IReadOnlyList<ResponseInputTurn> UserText(string text) =>
        new[]
        {
            new ResponseInputTurn
            {
                Role = ChatRole.User,
                Items = new[] { new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = text } },
            },
        };

    private static async Task<List<ResponseChunk>> StreamAsync(
        ResponsesHttpClient client,
        IReadOnlyList<ResponseInputTurn> input,
        string modelId = "test-model",
        string? previousResponseId = null,
        ChatCompletionOptions? options = null,
        CancellationToken ct = default)
    {
        var list = new List<ResponseChunk>();
        await foreach (var chunk in client.StreamAsync(BaseUrl, modelId, input, previousResponseId, options, ct))
        {
            list.Add(chunk);
        }
        return list;
    }

    private static void AssertStoredResponseDeleted(CapturingHandler captured, string responseId)
    {
        Assert.Equal(2, captured.Requests.Count);
        AssertStoredPost(captured.Requests[0]);
        var delete = captured.Requests[1];
        Assert.Equal(HttpMethod.Delete, delete.Method);
        Assert.Equal(
            new Uri(BaseUrl, $"/v1/responses/{Uri.EscapeDataString(responseId)}"),
            delete.RequestUri);
    }

    private static void AssertStoredPost(CapturedRequest request)
    {
        Assert.Equal(HttpMethod.Post, request.Method);
        using var document = JsonDocument.Parse(request.RequestBody!);
        Assert.True(document.RootElement.GetProperty("store").GetBoolean());
    }

    private static ValueTask<int> ThrowOriginalStreamFailure(IOException exception) =>
        throw exception;

    private sealed class ThrowingWarningLogger(Exception primaryException) : ILogger
    {
        private readonly Exception _primaryException = primaryException;

        public int WarningAttempts { get; private set; }
        public string? PrimaryStackTraceAtWarning { get; private set; }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull =>
            null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) =>
            logLevel == Microsoft.Extensions.Logging.LogLevel.Warning;

        public void Log<TState>(
            Microsoft.Extensions.Logging.LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                return;
            }

            WarningAttempts++;
            PrimaryStackTraceAtWarning = _primaryException.StackTrace;
            throw new DirectoryNotFoundException("The daemon log directory is unavailable.");
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses;
        private readonly List<CapturedRequest> _requests = [];
        public IReadOnlyList<CapturedRequest> Requests => _requests;
        public string? RequestBody => _requests.LastOrDefault()?.RequestBody;
        public Uri? RequestUri => _requests.LastOrDefault()?.RequestUri;
        public HttpMethod? Method => _requests.LastOrDefault()?.Method;
        public IReadOnlyList<string> AcceptHeaders =>
            _requests.LastOrDefault()?.AcceptHeaders ?? Array.Empty<string>();

        public CapturingHandler(IEnumerable<HttpResponseMessage> responses)
        {
            _responses = new Queue<HttpResponseMessage>(responses);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? requestBody = null;
            if (request.Content is not null)
            {
                requestBody = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            _requests.Add(new CapturedRequest(
                request.Method,
                request.RequestUri,
                requestBody,
                request.Headers.Accept.Select(a => a.ToString()).ToArray(),
                cancellationToken.IsCancellationRequested));
            if (_responses.Count > 0)
            {
                return _responses.Dequeue();
            }
            if (request.Method == HttpMethod.Delete)
            {
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            throw new InvalidOperationException("No HTTP response was configured for the request.");
        }
    }

    private sealed record CapturedRequest(
        HttpMethod Method,
        Uri? RequestUri,
        string? RequestBody,
        IReadOnlyList<string> AcceptHeaders,
        bool CancellationRequestedAtSend);

    private sealed class TerminalThenFailureStream(
        string content,
        Func<CancellationToken, ValueTask<int>> afterContent) : Stream
    {
        private readonly byte[] _content = Encoding.UTF8.GetBytes(content);
        private int _position;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _content.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override Task<int> ReadAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_position >= _content.Length)
            {
                return afterContent(cancellationToken);
            }

            var count = Math.Min(buffer.Length, _content.Length - _position);
            _content.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return ValueTask.FromResult(count);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) =>
            throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();
    }
}
