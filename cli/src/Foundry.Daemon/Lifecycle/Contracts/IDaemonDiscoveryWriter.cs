// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

/// <summary>
/// Lifecycle abstraction for the daemon discovery file.
/// </summary>

namespace Foundry.Daemon.Lifecycle.Contracts;

/// <summary>
/// Discovery file (~/.foundry/daemon.json) writer. The production
/// implementation maps this lifecycle contract to <c>DaemonDiscoveryFile</c>
/// with atomic tmp+rename semantics and source-gen JSON.
/// </summary>
internal interface IDaemonDiscoveryWriter
{
    /// <summary>
    /// Atomically writes the discovery file at <c>~/.foundry/daemon.json</c>.
    /// Implementations must use tmp+rename so partial files never appear.
    /// </summary>
    Task WriteAsync(DaemonDiscoveryInfo info, CancellationToken ct);

    /// <summary>
    /// Deletes the discovery file. Idempotent — must succeed if the file does
    /// not exist (called from cleanup paths during shutdown and startup failure).
    /// </summary>
    Task DeleteAsync(CancellationToken ct);
}

/// <summary>
/// Snapshot of daemon identity persisted to <c>~/.foundry/daemon.json</c> for
/// the CLI's first-start race resolution. Includes
/// <c>ProtocolVersion</c> for handshake validation; deliberately omits
/// <c>cli_version</c> per the discovery-file contract.
/// </summary>
internal sealed record DaemonDiscoveryInfo(
    int Pid,
    string[] WebUrls,
    int ProtocolVersion,
    string DaemonVersion,
    string PackageVersion,
    string SdkVersion,
    DateTimeOffset StartedAt,
    string LogFile,
    string? SdkPackageVersion = null,
    string? RuntimePackageVersion = null,
    string? OrtPackageVersion = null,
    string? OrtGenAiPackageVersion = null,
    string? NativeRuntimeVersion = null,
    string? NativeOrtVersion = null,
    // Legacy fields retained for compatibility with older CLI builds.
    string? FoundryLocalCoreVersion = null,
    string? OrtVersion = null,
    string? OrtGenAiVersion = null,
    string? FoundryLocalRuntimeVersion = null);
