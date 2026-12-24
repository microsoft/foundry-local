// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;

namespace Foundry.Core.Tests.Errors;

public class DaemonExceptionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void DaemonUnreachable_HasServerExitCode()
    {
        var ex = new DaemonUnreachableException("connect failed");

        Assert.Equal(ErrorCode.ServerError, ex.ErrorCode);
        Assert.Equal(4, ex.ExitCode);
        Assert.Equal("connect failed", ex.Message);
        Assert.NotNull(ex.Hint);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DaemonNotReady_PropagatesState()
    {
        var ex = new DaemonNotReadyException(DaemonState.Initializing, "EP install in progress");

        Assert.Equal(ErrorCode.ServerError, ex.ErrorCode);
        Assert.Equal(4, ex.ExitCode);
        Assert.Equal(DaemonState.Initializing, ex.State);
        Assert.NotNull(ex.Hint);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DaemonShuttingDown_HasServerExitCode()
    {
        var ex = new DaemonShuttingDownException();

        Assert.Equal(ErrorCode.ServerError, ex.ErrorCode);
        Assert.Equal(4, ex.ExitCode);
        Assert.NotNull(ex.Hint);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DaemonStartupFailed_PropagatesDiagnostic()
    {
        var ex = new DaemonStartupFailedException("EP download timed out");

        Assert.Equal(ErrorCode.ServerError, ex.ErrorCode);
        Assert.Equal(4, ex.ExitCode);
        Assert.Equal("EP download timed out", ex.Diagnostic);
        Assert.Contains("EP download timed out", ex.Message);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DaemonProtocolVersionMismatch_PropagatesVersions()
    {
        var ex = new DaemonProtocolVersionMismatchException(expectedVersion: 1, actualVersion: 2);

        Assert.Equal(ErrorCode.ServerError, ex.ErrorCode);
        Assert.Equal(4, ex.ExitCode);
        Assert.Equal(1, ex.ExpectedVersion);
        Assert.Equal(2, ex.ActualVersion);
        Assert.Contains("expected 1", ex.Message);
        Assert.Contains("reported 2", ex.Message);
    }
}
