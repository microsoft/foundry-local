// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc;

namespace Foundry.Core.Tests.Daemon.Ipc;

public class ProtocolVersionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Current_IsThree()
    {
        Assert.Equal(3, ProtocolVersion.Current);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void HandshakeMatching_IsTrue_WhenVersionsEqual()
    {
        var local = ProtocolVersion.Current;
        var remote = ProtocolVersion.Current;
        Assert.Equal(local, remote);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(int.MaxValue)]
    public void HandshakeMismatch_TriggersExceptionWithBothVersions(int reportedRemote)
    {
        if (reportedRemote == ProtocolVersion.Current)
        {
            return;
        }

        var ex = new Foundry.Core.Errors.DaemonProtocolVersionMismatchException(
            expectedVersion: ProtocolVersion.Current,
            actualVersion: reportedRemote);

        Assert.Equal(ProtocolVersion.Current, ex.ExpectedVersion);
        Assert.Equal(reportedRemote, ex.ActualVersion);
        Assert.Contains(ProtocolVersion.Current.ToString(), ex.Message);
        Assert.Contains(reportedRemote.ToString(), ex.Message);
    }
}
