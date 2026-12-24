// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon;
using Foundry.Core.Daemon.Ipc;
using Foundry.DaemonClient.Process;

namespace Foundry.DaemonClient.Tests.Process;

[Trait("Category", "Unit")]
public sealed class SystemDaemonProcessMonitorTests
{
    [Fact]
    public void IsPresent_MatchingEnumerableProcess_ReturnsTrueWithoutUsingHasExited()
    {
        using var current = System.Diagnostics.Process.GetCurrentProcess();
        var discovery = CreateDiscovery(
            current.Id,
            current.StartTime.ToUniversalTime().AddSeconds(1));
        var monitor = new SystemDaemonProcessMonitor(
            () => new[] { System.Diagnostics.Process.GetCurrentProcess() },
            current.ProcessName);

        Assert.True(monitor.IsPresent(discovery));
    }

    [Fact]
    public void IsPresent_ReusedProcessId_ReturnsFalse()
    {
        using var current = System.Diagnostics.Process.GetCurrentProcess();
        var discovery = CreateDiscovery(
            current.Id,
            current.StartTime.ToUniversalTime().AddSeconds(-1));
        var monitor = new SystemDaemonProcessMonitor(
            () => new[] { System.Diagnostics.Process.GetCurrentProcess() },
            current.ProcessName);

        Assert.False(monitor.IsPresent(discovery));
    }

    [Fact]
    public void IsPresent_MissingProcessId_ReturnsFalse()
    {
        using var current = System.Diagnostics.Process.GetCurrentProcess();
        var discovery = CreateDiscovery(int.MaxValue, DateTimeOffset.UtcNow);
        var monitor = new SystemDaemonProcessMonitor(
            () => new[] { System.Diagnostics.Process.GetCurrentProcess() },
            current.ProcessName);

        Assert.False(monitor.IsPresent(discovery));
    }

    private static DaemonDiscoveryInfo CreateDiscovery(
        int processId,
        DateTimeOffset startedAt) =>
        new(
            ProcessId: processId,
            WebUrls: Array.Empty<string>(),
            ProtocolVersion: ProtocolVersion.Current,
            DaemonVersion: "1.0.0",
            PackageVersion: "1.0.0",
            SdkVersion: "1.0.0",
            StartedAt: startedAt,
            LogFile: "daemon.log");
}
