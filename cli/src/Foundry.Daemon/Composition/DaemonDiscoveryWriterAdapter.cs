// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon;
using Foundry.Daemon.Lifecycle.Contracts;
using CoreInfo = Foundry.Core.Daemon.DaemonDiscoveryInfo;
using LifecycleInfo = Foundry.Daemon.Lifecycle.Contracts.DaemonDiscoveryInfo;

namespace Foundry.Daemon.Composition;

/// <summary>
/// Adapts the production <see cref="DaemonDiscoveryFile"/> static helpers
/// to the <see cref="IDaemonDiscoveryWriter"/> contract that
/// <c>DaemonStartup</c> / <c>DaemonShutdown</c> consume. Translates the
/// lifecycle-tier <see cref="LifecycleInfo"/> record
/// to the canonical <see cref="CoreInfo"/> record that gets serialised on
/// the wire.
/// </summary>
internal sealed class DaemonDiscoveryWriterAdapter : IDaemonDiscoveryWriter
{
    public Task WriteAsync(LifecycleInfo info, CancellationToken ct)
    {
        var wire = new CoreInfo(
            ProcessId: info.Pid,
            WebUrls: info.WebUrls,
            ProtocolVersion: info.ProtocolVersion,
            DaemonVersion: info.DaemonVersion,
            PackageVersion: info.PackageVersion,
            SdkVersion: info.SdkVersion,
            StartedAt: info.StartedAt,
            LogFile: info.LogFile,
            SdkPackageVersion: info.SdkPackageVersion,
            RuntimePackageVersion: info.RuntimePackageVersion,
            OrtPackageVersion: info.OrtPackageVersion,
            OrtGenAiPackageVersion: info.OrtGenAiPackageVersion,
            NativeRuntimeVersion: info.NativeRuntimeVersion,
            NativeOrtVersion: info.NativeOrtVersion,
            FoundryLocalCoreVersion: info.FoundryLocalCoreVersion,
            OrtVersion: info.OrtVersion,
            OrtGenAiVersion: info.OrtGenAiVersion,
            FoundryLocalRuntimeVersion: info.FoundryLocalRuntimeVersion);
        return DaemonDiscoveryFile.WriteAsync(wire, ct);
    }

    public Task DeleteAsync(CancellationToken ct)
    {
        DaemonDiscoveryFile.Delete();
        return Task.CompletedTask;
    }
}
