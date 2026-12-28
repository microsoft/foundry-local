// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using Foundry.Core.Errors;
using Microsoft.AI.Foundry.Local;

namespace Foundry.Core.Tests.Errors;

public class ErrorClassifierTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Classify_FoundryException_PassesThroughUnchanged()
    {
        var original = new ModelNotFoundException("phi-4-mini");

        var result = ErrorClassifier.Classify(original);

        Assert.Same(original, result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Classify_OutOfMemory_BecomesInsufficientMemory()
    {
        var oom = new OutOfMemoryException();

        var result = ErrorClassifier.Classify(oom);

        Assert.IsType<Foundry.Core.Errors.InsufficientMemoryException>(result);
        Assert.Equal(ErrorCode.OutOfMemory, result.ErrorCode);
        Assert.Same(oom, result.InnerException);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Classify_TaskCanceled_IsCancelled()
    {
        var tce = new TaskCanceledException();

        var result = ErrorClassifier.Classify(tce);

        Assert.Equal(ErrorCode.Cancelled, result.ErrorCode);
        Assert.Equal(130, result.ExitCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Classify_OperationCanceled_IsCancelled()
    {
        var oce = new OperationCanceledException();

        var result = ErrorClassifier.Classify(oce);

        Assert.Equal(ErrorCode.Cancelled, result.ErrorCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Classify_TaskCanceledWrappingTimeout_IsNetwork()
    {
        // HttpClient timeout pattern: TaskCanceledException(TimeoutException).
        var inner = new TimeoutException("timed out");
        var tce = new TaskCanceledException("request cancelled", inner);

        var result = ErrorClassifier.Classify(tce);

        Assert.IsType<NetworkException>(result);
        Assert.Equal(ErrorCode.NetworkError, result.ErrorCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Classify_HttpRequestException_WithSslInner_IsSslError()
    {
        var ssl = new AuthenticationException("bad cert");
        var http = new HttpRequestException("ssl failed", ssl);

        var result = ErrorClassifier.Classify(http);

        Assert.IsType<NetworkException>(result);
        Assert.Equal(ErrorCode.SslError, result.ErrorCode);
        Assert.Contains("HTTPS_PROXY", result.Hint!, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Classify_HttpRequestException_WithSocketInner_IsNetwork()
    {
        var sock = new SocketException();
        var http = new HttpRequestException("connection refused", sock);

        var result = ErrorClassifier.Classify(http);

        Assert.IsType<NetworkException>(result);
        Assert.Equal(ErrorCode.NetworkError, result.ErrorCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Classify_HttpRequestException_With5xx_IsServerError()
    {
        var http = new HttpRequestException(
            HttpRequestError.Unknown, "boom", inner: null, statusCode: HttpStatusCode.InternalServerError);

        var result = ErrorClassifier.Classify(http);

        Assert.IsType<ServerException>(result);
        Assert.Equal(ErrorCode.ServerError, result.ErrorCode);
        Assert.Equal(4, result.ExitCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Classify_HttpRequestException_With4xx_FallsBackToNetwork()
    {
        // 4xx is not in the classifier's HTTP table — we don't try to invent a category.
        var http = new HttpRequestException(
            HttpRequestError.Unknown, "not found", inner: null, statusCode: HttpStatusCode.NotFound);

        var result = ErrorClassifier.Classify(http);

        Assert.Equal(ErrorCode.NetworkError, result.ErrorCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Classify_BareSocketException_IsNetwork()
    {
        var sock = new SocketException();

        var result = ErrorClassifier.Classify(sock);

        Assert.IsType<NetworkException>(result);
        Assert.Equal(ErrorCode.NetworkError, result.ErrorCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Classify_UnauthorizedAccess_IsPermissionError()
    {
        var ua = new UnauthorizedAccessException("nope");

        var result = ErrorClassifier.Classify(ua);

        Assert.IsType<PermissionException>(result);
        Assert.Equal(ErrorCode.PermissionError, result.ErrorCode);
        Assert.Equal(6, result.ExitCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Classify_IOException_IsFileIoError()
    {
        var io = new IOException("disk full");

        var result = ErrorClassifier.Classify(io);

        Assert.IsType<PermissionException>(result);
        Assert.Equal(ErrorCode.FileIoError, result.ErrorCode);
        Assert.Equal(6, result.ExitCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Classify_FoundryLocalException_BecomesServerErrorWithSdkMessage()
    {
        var sdk = new FoundryLocalException("model failed to load");

        var result = ErrorClassifier.Classify(sdk);

        Assert.IsType<ServerException>(result);
        Assert.Equal(ErrorCode.ServerError, result.ErrorCode);
        // SDK's message is forwarded verbatim — no synthesized stand-in.
        Assert.Equal("model failed to load", result.Message);
        Assert.Same(sdk, result.InnerException);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Classify_DerivedFoundryLocalException_BecomesServerErrorWithSdkMessage()
    {
        var sdk = new DerivedFoundryLocalException("derived sdk failure");

        var result = ErrorClassifier.Classify(sdk);

        Assert.IsType<ServerException>(result);
        Assert.Equal(ErrorCode.ServerError, result.ErrorCode);
        Assert.Equal("derived sdk failure", result.Message);
        Assert.Same(sdk, result.InnerException);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Classify_UnknownException_BecomesInternalError()
    {
        var weird = new InvalidOperationException("???");

        var result = ErrorClassifier.Classify(weird);

        Assert.Equal(ErrorCode.InternalError, result.ErrorCode);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("foundry report", result.Hint!, StringComparison.Ordinal);
        Assert.Same(weird, result.InnerException);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Classify_Null_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => ErrorClassifier.Classify(null!));
    }
}
