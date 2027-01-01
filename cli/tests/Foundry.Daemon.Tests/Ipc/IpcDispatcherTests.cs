// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Net;
using System.Text.Json;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Ipc;
using Foundry.Daemon.Sdk;
using Foundry.Daemon.Sdk.Responses;
using Microsoft.AI.Foundry.Local;

namespace Foundry.Daemon.Tests.Ipc;

[Trait("Category", "Unit")]
public class IpcDispatcherTests
{
    private sealed class StubStateProvider : IDaemonStateProvider
    {
        public DaemonState CurrentState { get; set; } = DaemonState.Ready;
        public string? StartupFailureDiagnostic { get; set; }
    }

    private sealed class CapturingChannel : IIpcResponseChannel
    {
        public List<(string corr, string op, string? error, string? msg, JsonElement payload)> Errors { get; } = new();
        public List<(string corr, string op, JsonElement result)> Responses { get; } = new();
        public List<(string corr, string op, string stage)> Progresses { get; } = new();
        public List<(string corr, string op, string evt)> StreamEvents { get; } = new();

        public Task SendErrorAsync(string c, string o, string k, string m, JsonElement p, CancellationToken ct)
        { Errors.Add((c, o, k, m, p.Clone())); return Task.CompletedTask; }
        public Task SendResponseAsync(string c, string o, JsonElement r, CancellationToken ct)
        { Responses.Add((c, o, r.Clone())); return Task.CompletedTask; }
        public Task SendProgressAsync(string c, string o, string stage, double? pct, string? msg, JsonElement p, CancellationToken ct)
        { Progresses.Add((c, o, stage)); return Task.CompletedTask; }
        public Task SendStreamEventAsync(string c, string o, string evt, JsonElement p, CancellationToken ct)
        { StreamEvents.Add((c, o, evt)); return Task.CompletedTask; }
    }

    private static IpcRequest MakeRequest(string opId, string correlationId = "cid-1")
        => new IpcRequest(opId, JsonDocument.Parse("{}").RootElement) { CorrelationId = correlationId };

    private sealed class ContextOverflowHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent(
                    "{\"error\":{\"message\":\"input_ids size (270) + current sequence length (0) exceeds max length (215)\"}}"),
            });
    }

    [Fact]
    public async Task Responses_http_context_overflow_preserves_invalid_argument_and_guidance()
    {
        using var http = new HttpClient(new ContextOverflowHandler());
        var responses = new ResponsesHttpClient(http);
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        var channel = new CapturingChannel();
        var input = new[]
        {
            new ResponseInputTurn
            {
                Role = ChatRole.User,
                Items = [new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = "hi" }],
            },
        };
        dispatcher.RegisterHandler(IpcOpRegistry.ResponsesComplete, async (_, _, ct) =>
        {
            await foreach (var chunk in responses.StreamAsync(
                new Uri("http://127.0.0.1:5273"), "vision-model", input, null, null, ct))
            {
                Assert.Fail("A rejected request must not produce response chunks.");
            }
        });

        await dispatcher.DispatchAsync(
            MakeRequest(IpcOpRegistry.ResponsesComplete), channel, CancellationToken.None);

        var error = Assert.Single(channel.Errors);
        Assert.Equal(IpcErrorKinds.InvalidArgument, error.error);
        var mapped = IpcErrorMapping.ToException(
            new IpcError(error.op, error.error!, error.msg!, error.payload));
        Assert.Equal(ErrorCode.InvalidArgument, mapped.ErrorCode);
        Assert.Equal(2, mapped.ExitCode);
        Assert.Contains("exceeds max length", mapped.Message, StringComparison.Ordinal);
        Assert.Contains("shorten the prompt", mapped.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("foundry report", mapped.Hint ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("foundry server", mapped.Hint ?? string.Empty, StringComparison.Ordinal);
        Assert.Empty(channel.Responses);
        Assert.Empty(channel.StreamEvents);
    }

    [Theory]
    [InlineData("The model directory is invalid.", "Provide a directory containing \"model.onnx\" and tokenizer files.", false)]
    [InlineData("A model named 'local-model' already exists.", "Choose a different name or unregister 'local-model' first.", false)]
    [InlineData("Registration failed.", "Check the local model registration and try again.", true)]
    public async Task Classified_handler_hint_survives_dispatch_wire_and_client_mapping(
        string message, string hint, bool serverFailure)
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        var channel = new CapturingChannel();
        var expectedCode = serverFailure ? ErrorCode.InternalError : ErrorCode.InvalidArgument;
        var expectedKind = serverFailure ? IpcErrorKinds.InternalError : IpcErrorKinds.InvalidArgument;
        var failure = serverFailure
            ? new ServerException(message, hint)
            : new FoundryException(ErrorCode.InvalidArgument, message, hint);
        dispatcher.RegisterHandler(IpcOps.ModelRegister, (_, _, _) => throw failure);

        await dispatcher.DispatchAsync(MakeRequest(IpcOps.ModelRegister), channel, CancellationToken.None);

        var error = Assert.Single(channel.Errors);
        IpcMessage frame = new IpcError(error.op, error.error!, error.msg!, error.payload)
        {
            CorrelationId = error.corr,
        };
        var json = JsonSerializer.Serialize(frame, IpcJsonContext.Default.IpcMessage);
        var received = Assert.IsType<IpcError>(
            JsonSerializer.Deserialize(json, IpcJsonContext.Default.IpcMessage));
        var mapped = IpcErrorMapping.ToException(received);

        Assert.Same(mapped, ErrorClassifier.Classify(mapped));
        Assert.Equal("cid-1", received.CorrelationId);
        Assert.Equal(IpcOps.ModelRegister, received.OpId);
        Assert.Equal(expectedKind, received.ErrorKind);
        Assert.Equal(expectedCode, mapped.ErrorCode);
        Assert.Equal(serverFailure ? 1 : 2, mapped.ExitCode);
        Assert.Equal(message, mapped.Message);
        Assert.Equal(hint, mapped.Hint);
        Assert.Null(mapped.InnerException);
        Assert.Empty(channel.Responses);
    }

    [Fact]
    public async Task Unknown_op_emits_UnknownOp_error_without_invoking_any_handler()
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        var channel = new CapturingChannel();

        await dispatcher.DispatchAsync(MakeRequest("no.such.op"), channel, CancellationToken.None);

        var err = Assert.Single(channel.Errors);
        Assert.Equal(IpcErrorKinds.UnknownOp, err.error);
    }

    [Fact]
    public async Task NotReady_state_yields_DaemonNotReady_error_with_state_payload()
    {
        var stateProvider = new StubStateProvider { CurrentState = DaemonState.Initializing };
        var dispatcher = new IpcDispatcher(stateProvider);
        var channel = new CapturingChannel();

        await dispatcher.DispatchAsync(MakeRequest(IpcOpRegistry.CatalogList), channel, CancellationToken.None);

        var err = Assert.Single(channel.Errors);
        Assert.Equal(IpcErrorKinds.DaemonNotReady, err.error);
        Assert.Equal("initializing", err.payload.GetProperty("state").GetString());
    }

    [Fact]
    public async Task Stopping_state_yields_DaemonShuttingDown_error_for_subscribe()
    {
        var stateProvider = new StubStateProvider { CurrentState = DaemonState.Stopping };
        var dispatcher = new IpcDispatcher(stateProvider);
        var channel = new CapturingChannel();

        await dispatcher.DispatchAsync(MakeRequest(IpcOpRegistry.DaemonStartupSubscribe), channel, CancellationToken.None);

        var err = Assert.Single(channel.Errors);
        Assert.Equal(IpcErrorKinds.DaemonShuttingDown, err.error);
    }

    [Fact]
    public async Task Failed_state_replays_StartupFailed_with_diagnostic_for_SDK_op()
    {
        var stateProvider = new StubStateProvider
        {
            CurrentState = DaemonState.Failed,
            StartupFailureDiagnostic = "Could not bind to port 5273 — already in use.",
        };
        var dispatcher = new IpcDispatcher(stateProvider);
        var channel = new CapturingChannel();

        await dispatcher.DispatchAsync(MakeRequest(IpcOpRegistry.CatalogList), channel, CancellationToken.None);

        var err = Assert.Single(channel.Errors);
        Assert.Equal(IpcErrorKinds.DaemonStartupFailed, err.error);
        Assert.Equal("Could not bind to port 5273 — already in use.", err.payload.GetProperty("diagnostic").GetString());
    }

    [Fact]
    public async Task Failed_state_replays_StartupFailed_even_when_diagnostic_is_null()
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider { CurrentState = DaemonState.Failed });
        var channel = new CapturingChannel();

        await dispatcher.DispatchAsync(MakeRequest(IpcOpRegistry.CatalogList), channel, CancellationToken.None);

        var err = Assert.Single(channel.Errors);
        Assert.Equal(IpcErrorKinds.DaemonStartupFailed, err.error);
        // Fallback message is non-empty even without a cached diagnostic.
        Assert.False(string.IsNullOrEmpty(err.msg));
    }

    [Fact]
    public async Task Admitted_request_invokes_handler()
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider { CurrentState = DaemonState.Ready });
        var channel = new CapturingChannel();
        var handlerInvoked = false;

        dispatcher.RegisterHandler(IpcOpRegistry.DaemonStatus, async (req, ch, ct) =>
        {
            handlerInvoked = true;
            await ch.SendResponseAsync(req.CorrelationId, req.OpId, JsonDocument.Parse("{\"ok\":true}").RootElement, ct);
        });

        await dispatcher.DispatchAsync(MakeRequest(IpcOpRegistry.DaemonStatus), channel, CancellationToken.None);

        Assert.True(handlerInvoked);
        Assert.Single(channel.Responses);
        Assert.Empty(channel.Errors);
    }

    [Fact]
    public async Task Handler_throwing_yields_OpHandlerFailed_error()
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider { CurrentState = DaemonState.Ready });
        var channel = new CapturingChannel();

        dispatcher.RegisterHandler(IpcOpRegistry.DaemonStatus, (req, ch, ct) =>
            throw new InvalidOperationException("handler boom"));

        await dispatcher.DispatchAsync(MakeRequest(IpcOpRegistry.DaemonStatus), channel, CancellationToken.None);

        var err = Assert.Single(channel.Errors);
        Assert.Equal(IpcErrorKinds.OpHandlerFailed, err.error);
        Assert.Contains("handler boom", err.msg);
    }

    [Theory]
    [InlineData(IpcOpRegistry.DaemonStatus)]
    [InlineData(IpcOpRegistry.ModelDownload)]
    [InlineData(IpcOpRegistry.ChatComplete)]
    [InlineData(IpcOpRegistry.ResponsesComplete)]
    public async Task Handler_server_failure_without_health_evidence_uses_internal_report_guidance(string opId)
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider { CurrentState = DaemonState.Ready });
        var channel = new CapturingChannel();

        dispatcher.RegisterHandler(opId, (_, _, _) =>
            throw new ServerException("The handler failed without daemon-health evidence."));

        await dispatcher.DispatchAsync(MakeRequest(opId), channel, CancellationToken.None);

        var error = Assert.Single(channel.Errors);
        Assert.Equal(IpcErrorKinds.InternalError, error.error);

        var mapped = IpcErrorMapping.ToException(new IpcError(
            error.op,
            error.error!,
            error.msg!,
            error.payload));
        Assert.Equal(ErrorCode.InternalError, mapped.ErrorCode);
        Assert.Equal(1, mapped.ExitCode);
        Assert.Contains("foundry report", mapped.Hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server stop", mapped.Hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server start", mapped.Hint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Handler_responses_web_service_unavailable_preserves_server_health_error()
    {
        var failure = Assert.Throws<ServerException>(
            () => ResponsesService.SelectLoopbackUrl(Array.Empty<string>()));
        var dispatcher = new IpcDispatcher(new StubStateProvider { CurrentState = DaemonState.Ready });
        var channel = new CapturingChannel();
        dispatcher.RegisterHandler(IpcOpRegistry.ResponsesComplete, (_, _, _) => throw failure);

        await dispatcher.DispatchAsync(
            MakeRequest(IpcOpRegistry.ResponsesComplete), channel, CancellationToken.None);

        var error = Assert.Single(channel.Errors);
        Assert.Equal(IpcErrorKinds.ServerError, error.error);
        var mapped = IpcErrorMapping.ToException(
            new IpcError(error.op, error.error!, error.msg!, error.payload));
        Assert.Equal(4, mapped.ExitCode);
        Assert.Contains("foundry server", mapped.Hint, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Inspect the custom daemon transport configuration.")]
    public async Task Handler_explicit_daemon_health_failure_preserves_server_restart_remediation(string? hint)
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider { CurrentState = DaemonState.Ready });
        var channel = new CapturingChannel();

        dispatcher.RegisterHandler(IpcOpRegistry.DaemonStatus, (_, _, _) =>
            throw new DaemonUnreachableException("The daemon transport is unavailable.", hint));

        await dispatcher.DispatchAsync(
            MakeRequest(IpcOpRegistry.DaemonStatus),
            channel,
            CancellationToken.None);

        var error = Assert.Single(channel.Errors);
        Assert.Equal(IpcErrorKinds.ServerError, error.error);

        var mapped = IpcErrorMapping.ToException(new IpcError(
            error.op,
            error.error!,
            error.msg!,
            error.payload));
        Assert.Equal(ErrorCode.ServerError, mapped.ErrorCode);
        Assert.Equal(4, mapped.ExitCode);
        if (hint is null)
        {
            Assert.Contains("foundry server stop", mapped.Hint, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("foundry server start", mapped.Hint, StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            Assert.Equal(hint, mapped.Hint);
        }
    }

    [Theory]
    [InlineData(IpcOpRegistry.ChatComplete)]
    [InlineData(IpcOpRegistry.ResponsesComplete)]
    public async Task Handler_generation_limit_yields_classified_error(string opId)
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider { CurrentState = DaemonState.Ready });
        var channel = new CapturingChannel();

        dispatcher.RegisterHandler(opId, (_, _, _) =>
            throw new FoundryException(
                ErrorCode.GenerationLimit,
                "The model reached the output-token limit before producing visible assistant text.",
                "Increase --max-tokens and try again."));

        await dispatcher.DispatchAsync(MakeRequest(opId), channel, CancellationToken.None);

        var err = Assert.Single(channel.Errors);
        Assert.Equal(IpcErrorKinds.GenerationLimit, err.error);
        Assert.DoesNotContain("op_handler_failed", err.msg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("output-token limit", err.msg, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(IpcOpRegistry.ChatComplete, FoundryLocalErrorCode.InvalidArgument, IpcErrorKinds.InvalidArgument)]
    [InlineData(IpcOpRegistry.AudioTranscribeFile, FoundryLocalErrorCode.Network, IpcErrorKinds.NetworkError)]
    public async Task Chat_and_audio_sdk_failures_use_shared_mapping(
        string opId,
        FoundryLocalErrorCode sdkCode,
        string expectedKind)
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider { CurrentState = DaemonState.Ready });
        var channel = new CapturingChannel();

        dispatcher.RegisterHandler(opId, (_, _, _) =>
            throw new FoundryLocalException("sdk detail", sdkCode));

        await dispatcher.DispatchAsync(MakeRequest(opId), channel, CancellationToken.None);

        var err = Assert.Single(channel.Errors);
        Assert.Equal(expectedKind, err.error);
        Assert.Equal("sdk detail", err.msg);
    }

    [Theory]
    [InlineData(FoundryLocalErrorCode.Network, ErrorCode.NetworkError, 5, "sdk detail")]
    [InlineData(FoundryLocalErrorCode.InvalidArgument, ErrorCode.InvalidArgument, 2, "sdk detail")]
    [InlineData(FoundryLocalErrorCode.InvalidUsage, ErrorCode.InvalidArgument, 2, "sdk detail")]
    [InlineData(FoundryLocalErrorCode.OperationCancelled, ErrorCode.Cancelled, 130, "Operation cancelled.")]
    [InlineData(FoundryLocalErrorCode.Internal, ErrorCode.InternalError, 1, "The Foundry Local runtime reported an internal error. sdk detail")]
    [InlineData(FoundryLocalErrorCode.NotImplemented, ErrorCode.InternalError, 1, "The requested operation is not supported by this Foundry Local runtime.")]
    public void Sdk_error_codes_map_to_stable_cli_behavior(
        FoundryLocalErrorCode sdkCode,
        ErrorCode expectedCode,
        int expectedExit,
        string expectedMessage)
    {
        var sdkException = new FoundryLocalException("sdk detail", sdkCode);

        var mapped = Assert.IsAssignableFrom<FoundryException>(
            SdkErrorMapping.ToException(sdkException, CancellationToken.None));

        Assert.Equal(expectedCode, mapped.ErrorCode);
        Assert.Equal(expectedExit, mapped.ExitCode);
        Assert.Equal(expectedMessage, mapped.Message);
        Assert.DoesNotContain("foundry server stop", mapped.Hint ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Direct_internal_sdk_failure_preserves_native_diagnostic_across_ipc()
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        var channel = new CapturingChannel();
        dispatcher.RegisterHandler(IpcOpRegistry.ChatComplete, (_, _, _) =>
            throw new FoundryLocalException("EngineError 6: native diagnostic", FoundryLocalErrorCode.Internal));

        await dispatcher.DispatchAsync(
            MakeRequest(IpcOpRegistry.ChatComplete),
            channel,
            CancellationToken.None);

        var error = Assert.Single(channel.Errors);
        Assert.Equal(IpcErrorKinds.InternalError, error.error);
        Assert.Contains("EngineError 6: native diagnostic", error.msg, StringComparison.Ordinal);

        var clientError = IpcErrorMapping.ToException(
            new IpcError(error.op, error.error!, error.msg!, error.payload));
        Assert.Equal(ErrorCode.InternalError, clientError.ErrorCode);
        Assert.Contains("EngineError 6: native diagnostic", clientError.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(FoundryLocalErrorCode.Ok, "The Foundry Local SDK returned an error with an invalid success code.")]
    [InlineData((FoundryLocalErrorCode)999, "The Foundry Local SDK returned an unrecognized error code.")]
    public void Invalid_or_future_sdk_code_fails_safe(
        FoundryLocalErrorCode sdkCode,
        string expectedMessage)
    {
        var sdkException = new FoundryLocalException("sdk detail", sdkCode);

        var mapped = Assert.IsType<FoundryException>(
            SdkErrorMapping.ToException(sdkException, CancellationToken.None));

        Assert.Equal(ErrorCode.InternalError, mapped.ErrorCode);
        Assert.Equal(1, mapped.ExitCode);
        Assert.Equal(expectedMessage, mapped.Message);
        Assert.Contains("foundry report", mapped.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server stop", mapped.Hint!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(FoundryLocalErrorCode.InvalidArgument, ErrorCode.InvalidArgument)]
    [InlineData(FoundryLocalErrorCode.InvalidUsage, ErrorCode.InvalidArgument)]
    [InlineData(FoundryLocalErrorCode.Network, ErrorCode.NetworkError)]
    [InlineData(FoundryLocalErrorCode.Internal, ErrorCode.InternalError)]
    [InlineData(FoundryLocalErrorCode.NotImplemented, ErrorCode.InternalError)]
    public async Task Wrapped_sdk_failure_preserves_code_and_native_message(
        FoundryLocalErrorCode sdkCode, ErrorCode expected)
    {
        var native = new FoundryLocalException("native diagnostic", sdkCode);
        var wrapper = new FoundryLocalException("Error executing streaming request.",
            new FoundryLocalException("Error processing streaming callback data.", native));
        var mapped = SdkErrorMapping.ToException(wrapper, CancellationToken.None);

        Assert.Equal(expected, mapped.ErrorCode);
        Assert.Contains("native diagnostic", mapped.Message, StringComparison.Ordinal);
        Assert.Same(wrapper, mapped.InnerException);

        var dispatcher = new IpcDispatcher(new StubStateProvider());
        var channel = new CapturingChannel();
        dispatcher.RegisterHandler(IpcOpRegistry.ChatComplete, (_, _, _) => throw wrapper);
        await dispatcher.DispatchAsync(MakeRequest(IpcOpRegistry.ChatComplete), channel, CancellationToken.None);

        var error = Assert.Single(channel.Errors);
        var clientError = IpcErrorMapping.ToException(
            new IpcError(error.op, error.error!, error.msg!, error.payload));
        Assert.Equal(expected, clientError.ErrorCode);
        Assert.Contains("native diagnostic", clientError.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Wrapped_sdk_cancellation_preserves_category_and_caller_token(bool cancelled)
    {
        using var cts = new CancellationTokenSource();
        if (cancelled)
        {
            cts.Cancel();
        }
        var wrapper = new FoundryLocalException("Error executing streaming request.",
            new FoundryLocalException("native cancelled", FoundryLocalErrorCode.OperationCancelled));

        if (cancelled)
        {
            var ex = Assert.Throws<OperationCanceledException>(
                () => SdkErrorMapping.ToException(wrapper, cts.Token));
            Assert.Equal(cts.Token, ex.CancellationToken);
            Assert.Same(wrapper, ex.InnerException);
        }
        else
        {
            var ex = SdkErrorMapping.ToException(wrapper, cts.Token);
            Assert.Equal(ErrorCode.Cancelled, ex.ErrorCode);
            Assert.Equal(130, ex.ExitCode);
        }
    }

    [Fact]
    public void Null_sdk_code_fails_safe()
    {
        var sdkException = new FoundryLocalException("sdk detail");

        var mapped = Assert.IsType<FoundryException>(
            SdkErrorMapping.ToException(sdkException, CancellationToken.None));

        Assert.Equal(ErrorCode.InternalError, mapped.ErrorCode);
        Assert.Equal(1, mapped.ExitCode);
        Assert.Equal("The Foundry Local SDK returned an error without an error code.", mapped.Message);
        Assert.Contains("foundry report", mapped.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server stop", mapped.Hint!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(FoundryLocalErrorCode.NotImplemented, true)]
    [InlineData(FoundryLocalErrorCode.Network, false)]
    [InlineData(FoundryLocalErrorCode.InvalidArgument, false)]
    [InlineData(FoundryLocalErrorCode.InvalidUsage, false)]
    [InlineData(FoundryLocalErrorCode.OperationCancelled, false)]
    [InlineData(FoundryLocalErrorCode.Internal, false)]
    [InlineData(FoundryLocalErrorCode.Ok, false)]
    [InlineData((FoundryLocalErrorCode)999, false)]
    public void Audio_live_probe_only_treats_not_implemented_as_unsupported(
        FoundryLocalErrorCode sdkCode,
        bool expected)
    {
        var exception = new FoundryLocalException("sdk detail", sdkCode);

        Assert.Equal(expected, SdkAudioBackend.IsLiveUnsupportedError(exception));
    }

    [Fact]
    public void Audio_live_probe_does_not_treat_null_code_as_unsupported()
    {
        Assert.False(SdkAudioBackend.IsLiveUnsupportedError(
            new FoundryLocalException("sdk detail")));
    }

    [Fact]
    public void Caller_requested_sdk_cancellation_preserves_operation_cancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var sdkException = new FoundryLocalException(
            "sdk cancelled",
            FoundryLocalErrorCode.OperationCancelled);

        var mapped = Assert.Throws<OperationCanceledException>(
            () => SdkErrorMapping.ToException(sdkException, cts.Token));

        Assert.Equal(cts.Token, mapped.CancellationToken);
        Assert.Same(sdkException, mapped.InnerException);
    }

    [Fact]
    public async Task Handler_sdk_cancellation_propagates_when_caller_token_was_cancelled()
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider { CurrentState = DaemonState.Ready });
        var channel = new CapturingChannel();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        dispatcher.RegisterHandler(IpcOpRegistry.ChatComplete, (_, _, _) =>
            throw new FoundryLocalException(
                "sdk cancelled",
                FoundryLocalErrorCode.OperationCancelled));

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await dispatcher.DispatchAsync(MakeRequest(IpcOpRegistry.ChatComplete), channel, cts.Token));
        Assert.Empty(channel.Errors);
    }

    [Fact]
    public void Chat_output_token_exhaustion_preserves_terminal_metadata_for_client_classification()
    {
        var ex = Record.Exception(() =>
            ChatService.ThrowIfNoVisibleAssistantText(string.Empty, FinishReason.Length));

        Assert.Null(ex);
    }

    [Fact]
    public async Task Handler_OperationCanceledException_propagates_when_token_was_cancelled()
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider { CurrentState = DaemonState.Ready });
        var channel = new CapturingChannel();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        dispatcher.RegisterHandler(IpcOpRegistry.DaemonStatus, (req, ch, ct) =>
            throw new OperationCanceledException(ct));

        // Use ThrowsAnyAsync — runtime may surface OperationCanceledException
        // or the more-specific TaskCanceledException depending on how the
        // throw propagates through the await chain.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await dispatcher.DispatchAsync(MakeRequest(IpcOpRegistry.DaemonStatus), channel, cts.Token));
    }

    [Fact]
    public void RegisterHandler_throws_for_unknown_op()
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider());

        var ex = Assert.Throws<InvalidOperationException>(() =>
            dispatcher.RegisterHandler("not.in.registry", (_, _, _) => Task.CompletedTask));

        Assert.Contains("not.in.registry", ex.Message);
    }

    [Fact]
    public void RegisterHandler_throws_when_op_already_has_handler()
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider());
        dispatcher.RegisterHandler(IpcOpRegistry.DaemonStatus, (_, _, _) => Task.CompletedTask);

        Assert.Throws<InvalidOperationException>(() =>
            dispatcher.RegisterHandler(IpcOpRegistry.DaemonStatus, (_, _, _) => Task.CompletedTask));
    }

    [Fact]
    public async Task Op_in_registry_with_no_handler_emits_UnknownOp_error()
    {
        var dispatcher = new IpcDispatcher(new StubStateProvider { CurrentState = DaemonState.Ready });
        var channel = new CapturingChannel();
        // CatalogList is in the registry but no handler is bound here.

        await dispatcher.DispatchAsync(MakeRequest(IpcOpRegistry.CatalogList), channel, CancellationToken.None);

        var err = Assert.Single(channel.Errors);
        Assert.Equal(IpcErrorKinds.UnknownOp, err.error);
    }
}
