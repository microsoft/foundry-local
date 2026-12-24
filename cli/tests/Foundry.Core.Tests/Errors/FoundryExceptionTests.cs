// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;

namespace Foundry.Core.Tests.Errors;

public class FoundryExceptionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Base_AcceptsCustomHint_AndDerivesExitCodeFromErrorCode()
    {
        var ex = new FoundryException(ErrorCode.ServerError, "boom", "try restart");

        Assert.Equal(ErrorCode.ServerError, ex.ErrorCode);
        Assert.Equal("boom", ex.Message);
        Assert.Equal("try restart", ex.Hint);
        Assert.Equal(4, ex.ExitCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Base_NullHint_IsAllowed()
    {
        var ex = new FoundryException(ErrorCode.InternalError, "boom");

        Assert.Null(ex.Hint);
        Assert.Equal(1, ex.ExitCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Base_PreservesInnerException()
    {
        var inner = new InvalidOperationException("inner");
        var ex = new FoundryException(ErrorCode.InternalError, "outer", innerException: inner);

        Assert.Same(inner, ex.InnerException);
    }
}

public class ModelNotFoundExceptionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Construct_SetsExitCodeAndCode()
    {
        var ex = new ModelNotFoundException("phi-4-mini");

        Assert.Equal(ErrorCode.ModelNotFound, ex.ErrorCode);
        Assert.Equal(3, ex.ExitCode);
        Assert.Equal("phi-4-mini", ex.Alias);
        Assert.Contains("phi-4-mini", ex.Message, StringComparison.Ordinal);
        Assert.Contains("foundry model list", ex.Hint!, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Construct_AllowsHintOverride()
    {
        var ex = new ModelNotFoundException("phi-4-mini", hint: "Did you mean 'phi-3'?");

        Assert.Equal("Did you mean 'phi-3'?", ex.Hint);
    }
}

public class InsufficientMemoryExceptionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Construct_HasOomCodeAndExitOne()
    {
        var ex = new Foundry.Core.Errors.InsufficientMemoryException();

        Assert.Equal(ErrorCode.OutOfMemory, ex.ErrorCode);
        Assert.Equal(1, ex.ExitCode);
        Assert.Contains("memory", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("model list --variants", ex.Hint!, StringComparison.Ordinal);
    }
}

public class NetworkExceptionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void NetworkError_DefaultHintMentionsStatus()
    {
        var ex = new NetworkException("Network connection failed.");

        Assert.Equal(ErrorCode.NetworkError, ex.ErrorCode);
        Assert.Equal(5, ex.ExitCode);
        Assert.Contains("foundry status", ex.Hint!, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SslError_DefaultHintMentionsProxy()
    {
        var ex = new NetworkException("SSL/TLS connection failed.", errorCode: ErrorCode.SslError);

        Assert.Equal(ErrorCode.SslError, ex.ErrorCode);
        Assert.Equal(5, ex.ExitCode);
        Assert.Contains("HTTPS_PROXY", ex.Hint!, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Construct_WithIncompatibleErrorCode_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new NetworkException("x", errorCode: ErrorCode.ModelNotFound));
    }
}

public class ServerExceptionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Construct_DefaultsHintToServerRestart()
    {
        var ex = new ServerException("Foundry service returned an error.");

        Assert.Equal(ErrorCode.ServerError, ex.ErrorCode);
        Assert.Equal(4, ex.ExitCode);
        Assert.Contains("foundry server stop", ex.Hint!, StringComparison.Ordinal);
        Assert.Contains("foundry server start", ex.Hint!, StringComparison.Ordinal);
    }
}

public class PermissionExceptionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void PermissionError_HasDefaultHint()
    {
        var ex = new PermissionException("Permission denied.");

        Assert.Equal(ErrorCode.PermissionError, ex.ErrorCode);
        Assert.Equal(6, ex.ExitCode);
        Assert.Contains("permissions", ex.Hint!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void FileIoError_AlsoExitSix()
    {
        var ex = new PermissionException("Cannot access file.", errorCode: ErrorCode.FileIoError);

        Assert.Equal(ErrorCode.FileIoError, ex.ErrorCode);
        Assert.Equal(6, ex.ExitCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Construct_WithIncompatibleErrorCode_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new PermissionException("x", errorCode: ErrorCode.NetworkError));
    }
}
