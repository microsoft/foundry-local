// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Errors;

namespace Foundry.Core.Tests.Daemon;

[Trait("Category", "Unit")]
public sealed class IpcErrorMappingTests
{
    [Theory]
    [InlineData(IpcErrorKinds.InvalidArgument, ErrorCode.InvalidArgument)]
    [InlineData(IpcErrorKinds.InvalidArgs, ErrorCode.InvalidArgument)]
    [InlineData(IpcErrorKinds.ModelNotFound, ErrorCode.ModelNotFound)]
    [InlineData(IpcErrorKinds.NetworkError, ErrorCode.NetworkError)]
    [InlineData(IpcErrorKinds.ServerError, ErrorCode.ServerError)]
    [InlineData(IpcErrorKinds.PermissionError, ErrorCode.PermissionError)]
    [InlineData(IpcErrorKinds.GenerationLimit, ErrorCode.GenerationLimit)]
    [InlineData(IpcErrorKinds.InternalError, ErrorCode.InternalError)]
    [InlineData(IpcErrorKinds.OpHandlerFailed, ErrorCode.ServerError)]
    [InlineData(IpcErrorKinds.UnknownOp, ErrorCode.InternalError)]
    public void StructuredHint_ReachesCliClassifierWithoutWrapping(string kind, ErrorCode expectedCode)
    {
        using var payload = JsonDocument.Parse("{\"hint\":\"Use a different local model name.\"}");
        var error = new IpcError(IpcOps.ModelRegister, kind, "classified failure", payload.RootElement);
        var baseline = IpcErrorMapping.ToException(error with { Payload = default });

        var mapped = IpcErrorMapping.ToException(error);
        var classified = ErrorClassifier.Classify(mapped);

        Assert.Same(mapped, classified);
        Assert.Equal(baseline.GetType(), classified.GetType());
        Assert.Equal(expectedCode, classified.ErrorCode);
        Assert.Equal(baseline.ExitCode, classified.ExitCode);
        Assert.Equal("classified failure", classified.Message);
        Assert.Equal("Use a different local model name.", classified.Hint);
        Assert.Null(classified.InnerException);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"hint\":null}")]
    [InlineData("{\"hint\":42}")]
    [InlineData("{\"hint\":{}}")]
    [InlineData("[]")]
    public void MissingOrMalformedHint_RetainsDefaultGuidance(string json)
    {
        using var payload = JsonDocument.Parse(json);
        var mapped = IpcErrorMapping.ToException(new IpcError(
            IpcOps.ChatComplete, IpcErrorKinds.GenerationLimit, "limit reached", payload.RootElement));

        Assert.Equal("Increase --max-tokens and try again.", mapped.Hint);
    }

    [Theory]
    [InlineData(IpcOps.ChatComplete)]
    [InlineData(IpcOps.ResponsesComplete)]
    public void LegacyGenerationFailure_PreservesStructuredHint(string opId)
    {
        using var payload = JsonDocument.Parse("{\"hint\":\"Use a different local model name.\"}");
        var mapped = IpcErrorMapping.ToException(new IpcError(
            opId, IpcErrorKinds.OpHandlerFailed, "context window exceeded", payload.RootElement));

        Assert.Equal(ErrorCode.ServerError, mapped.ErrorCode);
        Assert.Equal(4, mapped.ExitCode);
        Assert.Equal("context window exceeded", mapped.Message);
        Assert.Equal("Use a different local model name.", mapped.Hint);
    }

    [Fact]
    public void InvalidArgs_MapsToInvalidArgument()
    {
        var ex = IpcErrorMapping.ToException(new IpcError(
            "audio.live.append",
            IpcErrorKinds.InvalidArgs,
            "audio.live.append requires a non-empty pcm payload.",
            default));

        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("pcm", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GenerationLimit_MapsToStableCategoryWithMaxTokensHint()
    {
        var ex = IpcErrorMapping.ToException(new IpcError(
            "chat.complete",
            IpcErrorKinds.GenerationLimit,
            "The model reached the output-token limit before producing visible assistant text.",
            default));

        Assert.Equal(ErrorCode.GenerationLimit, ex.ErrorCode);
        Assert.Equal(7, ex.ExitCode);
        Assert.DoesNotContain("IPC error", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--max-tokens", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server stop", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server start", ex.Hint!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(IpcOps.ChatComplete, "input_ids size (270) + current sequence length (0) exceeds max length (215)")]
    [InlineData(IpcOps.ResponsesComplete, "maximum context length exceeded")]
    [InlineData(IpcOps.ResponsesComplete, "a differently worded failure")]
    [InlineData(IpcOps.ModelDownload, "disk full")]
    public void HandlerFailure_UsesKindAndPreservesDiagnostic(string opId, string message)
    {
        var ex = IpcErrorMapping.ToException(new IpcError(
            opId,
            IpcErrorKinds.OpHandlerFailed,
            message,
            default));

        Assert.Equal(ErrorCode.ServerError, ex.ErrorCode);
        Assert.Equal(4, ex.ExitCode);
        Assert.Equal(message, ex.Message);
        Assert.Contains("foundry report", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--max-tokens", ex.Hint ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server stop", ex.Hint ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(IpcOps.ChatComplete, "input_ids size (270) + current sequence length (0) exceeds max length (215)")]
    [InlineData(IpcOps.ResponsesComplete, "context window exceeded")]
    [InlineData(IpcOps.ChatComplete, "CONTEXT_LENGTH_EXCEEDED")]
    [InlineData(IpcOps.ResponsesComplete, "prompt is too long")]
    [InlineData(IpcOps.ChatComplete, "Input token count exceeds the context capacity.")]
    public void LegacyGenerationFailure_PossibleContextOverflow_OffersTentativeGuidance(
        string opId, string message)
    {
        var ex = IpcErrorMapping.ToException(new IpcError(
            opId, IpcErrorKinds.OpHandlerFailed, message, default));

        Assert.Equal(ErrorCode.ServerError, ex.ErrorCode);
        Assert.Equal(4, ex.ExitCode);
        Assert.Equal(message, ex.Message);
        Assert.Contains("may", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("shorten the prompt", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fresh session", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("images", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("foundry report", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--max-tokens", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server", ex.Hint!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(IpcOps.ChatComplete, "a differently worded failure")]
    [InlineData(IpcOps.ResponsesComplete, "Invalid max_length option.")]
    [InlineData(IpcOps.ChatComplete, "Unable to allocate context buffer.")]
    public void LegacyGenerationFailure_UnknownCause_OffersConditionalGuidance(string opId, string message)
    {
        var ex = IpcErrorMapping.ToException(new IpcError(
            opId, IpcErrorKinds.OpHandlerFailed, message, default));

        Assert.Equal(4, ex.ExitCode);
        Assert.Equal(message, ex.Message);
        Assert.StartsWith("If the input exceeds", ex.Hint);
        Assert.Contains("shorten the prompt", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("foundry report", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--max-tokens", ex.Hint!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(IpcOps.ModelDownload, IpcErrorKinds.OpHandlerFailed, ErrorCode.ServerError)]
    [InlineData(IpcOps.ChatComplete, IpcErrorKinds.InternalError, ErrorCode.InternalError)]
    [InlineData(IpcOps.ResponsesComplete, IpcErrorKinds.InvalidArgument, ErrorCode.InvalidArgument)]
    [InlineData(IpcOps.ChatComplete, IpcErrorKinds.GenerationLimit, ErrorCode.GenerationLimit)]
    public void ContextGuidance_DoesNotOverrideOtherOperationsOrTypedErrors(
        string opId, string kind, ErrorCode expectedCode)
    {
        var ex = IpcErrorMapping.ToException(new IpcError(
            opId, kind, "context window exceeded", default));

        Assert.Equal(expectedCode, ex.ErrorCode);
        Assert.DoesNotContain("shorten the prompt", ex.Hint ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("may", ex.Hint ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(IpcErrorKinds.NetworkError, ErrorCode.NetworkError, 5)]
    [InlineData(IpcErrorKinds.InvalidArgument, ErrorCode.InvalidArgument, 2)]
    [InlineData(IpcErrorKinds.OperationCancelled, ErrorCode.Cancelled, 130)]
    [InlineData(IpcErrorKinds.InternalError, ErrorCode.InternalError, 1)]
    public void ClassifiedKind_MapsToStableCliBehavior(string kind, ErrorCode expectedCode, int expectedExit)
    {
        var ex = IpcErrorMapping.ToException(new IpcError(
            "chat.complete",
            kind,
            "classified failure",
            default));

        Assert.Equal(expectedCode, ex.ErrorCode);
        Assert.Equal(expectedExit, ex.ExitCode);
        Assert.DoesNotContain("foundry server stop", ex.Hint ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ExplicitServerError_RetainsDaemonRestartRemediation()
    {
        var ex = IpcErrorMapping.ToException(new IpcError(
            "daemon.status",
            IpcErrorKinds.ServerError,
            "The daemon health check failed.",
            default));

        Assert.Equal(ErrorCode.ServerError, ex.ErrorCode);
        Assert.Equal(4, ex.ExitCode);
        Assert.Contains("foundry server stop", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("foundry server start", ex.Hint!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UnknownKind_FailsSafeAsServerClassWithoutRestartHint()
    {
        var ex = IpcErrorMapping.ToException(new IpcError(
            "chat.complete",
            "future_sdk_failure",
            "future failure",
            default));

        Assert.Equal(ErrorCode.ServerError, ex.ErrorCode);
        Assert.Equal(4, ex.ExitCode);
        Assert.Contains("future_sdk_failure", ex.Message, StringComparison.Ordinal);
        Assert.Contains("future failure", ex.Message, StringComparison.Ordinal);
        Assert.Contains("foundry report", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server stop", ex.Hint!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void GenerationLimit_RoundTripsAndRetainsStableCliBehavior()
    {
        using var payloadDocument = JsonDocument.Parse("null");
        IpcMessage original = new IpcError(
            "chat.complete",
            IpcErrorKinds.GenerationLimit,
            "The model reached the output-token limit before producing visible assistant text.",
            payloadDocument.RootElement.Clone())
        {
            CorrelationId = "generation-limit",
        };

        var json = JsonSerializer.Serialize(original, IpcJsonContext.Default.IpcMessage);
        var roundTripped = Assert.IsType<IpcError>(
            JsonSerializer.Deserialize(json, IpcJsonContext.Default.IpcMessage));
        var ex = IpcErrorMapping.ToException(roundTripped);

        Assert.Equal(IpcErrorKinds.GenerationLimit, roundTripped.ErrorKind);
        Assert.Equal(ErrorCode.GenerationLimit, ex.ErrorCode);
        Assert.Equal(7, ex.ExitCode);
        Assert.Contains("--max-tokens", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server stop", ex.Hint!, StringComparison.OrdinalIgnoreCase);
    }
}
