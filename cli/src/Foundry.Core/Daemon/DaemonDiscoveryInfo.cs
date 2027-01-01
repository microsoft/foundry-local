// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Core.Daemon;

/// <summary>
/// Strongly-typed contents of the daemon's discovery file
/// <c>~/.foundry/daemon.json</c>.
/// </summary>
/// <remarks>
/// <para>
/// Written by the daemon after it transitions to Ready, deleted on graceful
/// shutdown. The CLI uses it for diagnostic-only consumption (e.g., to surface
/// PID and started-at timestamps via <c>foundry server status</c>); the IPC
/// pipe/socket address is intentionally NOT included here — both sides derive
/// it independently via <see cref="DaemonAddress.ForCurrentUser"/>.
/// </para>
/// <para>
/// <b>NO <c>cli_version</c></b>: the daemon doesn't know who
/// invoked it; that lives in the per-connection IPC handshake.
/// </para>
/// </remarks>
/// <param name="ProcessId">PID of the running <c>foundrylocald</c> process. Wire field is <c>"pid"</c>.</param>
/// <param name="WebUrls">
/// URLs hosted by the SDK's built-in OpenAI-compatible web service.
/// May be empty on platforms or configurations where the SDK's web service
/// isn't bound. Order is preserved as the SDK reports it.
/// </param>
/// <param name="ProtocolVersion">
/// IPC wire protocol version baked into the daemon. The CLI compares
/// it against its own compiled-in version during handshake; mismatch is a
/// hard fail.
/// </param>
/// <param name="DaemonVersion">Informational app version of <c>foundrylocald</c>.</param>
/// <param name="PackageVersion">Informational version of the installer package.</param>
/// <param name="SdkVersion">Informational version of the Foundry-Local SDK the daemon was built against.</param>
/// <param name="StartedAt">UTC timestamp when the daemon transitioned to Ready (ISO-8601 round-trip on the wire).</param>
/// <param name="LogFile">
/// Absolute path to the current day's log file under
/// <c>~/.foundry/logs/</c>. Used by <c>foundry server logs</c> and by support
/// tools — the daemon does not need to read this back, but it's load-bearing
/// for diagnostics.
/// </param>
/// <param name="SdkPackageVersion">Foundry Local SDK package version resolved at build/restore time.</param>
/// <param name="RuntimePackageVersion">Foundry Local Runtime package version resolved at build/restore time.</param>
/// <param name="OrtPackageVersion">ONNX Runtime package version resolved at build/restore time.</param>
/// <param name="OrtGenAiPackageVersion">ONNX Runtime GenAI package version resolved at build/restore time.</param>
/// <param name="NativeRuntimeVersion">Detected Foundry Local native runtime version, if available.</param>
/// <param name="NativeOrtVersion">Detected ONNX Runtime native version, if available.</param>
/// <param name="FoundryLocalCoreVersion">Legacy alias kept for compatibility.</param>
/// <param name="OrtVersion">Legacy alias kept for compatibility.</param>
/// <param name="OrtGenAiVersion">Legacy alias kept for compatibility.</param>
/// <param name="FoundryLocalRuntimeVersion">Legacy alias kept for compatibility.</param>
public sealed record DaemonDiscoveryInfo(
    [property: JsonPropertyName("pid")] int ProcessId,
    IReadOnlyList<string> WebUrls,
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
    string? FoundryLocalCoreVersion = null,
    string? OrtVersion = null,
    string? OrtGenAiVersion = null,
    string? FoundryLocalRuntimeVersion = null)
{
    // Records' compiler-generated Equals uses default equality on each
    // property — which for IReadOnlyList<string> is reference equality. After
    // a serialize/deserialize round-trip the WebUrls lists have different
    // identities, so we override Equals to use SequenceEqual on the list and
    // recompute the hash to match. Everything else stays compiler-generated.
    public bool Equals(DaemonDiscoveryInfo? other)
        => other is not null
           && ProcessId == other.ProcessId
           && ProtocolVersion == other.ProtocolVersion
           && DaemonVersion == other.DaemonVersion
           && PackageVersion == other.PackageVersion
           && SdkVersion == other.SdkVersion
           && StartedAt == other.StartedAt
           && LogFile == other.LogFile
           && SdkPackageVersion == other.SdkPackageVersion
           && RuntimePackageVersion == other.RuntimePackageVersion
           && OrtPackageVersion == other.OrtPackageVersion
           && OrtGenAiPackageVersion == other.OrtGenAiPackageVersion
           && NativeRuntimeVersion == other.NativeRuntimeVersion
           && NativeOrtVersion == other.NativeOrtVersion
           && FoundryLocalCoreVersion == other.FoundryLocalCoreVersion
           && OrtVersion == other.OrtVersion
           && OrtGenAiVersion == other.OrtGenAiVersion
           && FoundryLocalRuntimeVersion == other.FoundryLocalRuntimeVersion
           && WebUrls.SequenceEqual(other.WebUrls);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(ProcessId);
        hash.Add(ProtocolVersion);
        hash.Add(DaemonVersion);
        hash.Add(PackageVersion);
        hash.Add(SdkVersion);
        hash.Add(StartedAt);
        hash.Add(LogFile);
        hash.Add(SdkPackageVersion);
        hash.Add(RuntimePackageVersion);
        hash.Add(OrtPackageVersion);
        hash.Add(OrtGenAiPackageVersion);
        hash.Add(NativeRuntimeVersion);
        hash.Add(NativeOrtVersion);
        hash.Add(FoundryLocalCoreVersion);
        hash.Add(OrtVersion);
        hash.Add(OrtGenAiVersion);
        hash.Add(FoundryLocalRuntimeVersion);
        foreach (var url in WebUrls)
        {
            hash.Add(url);
        }
        return hash.ToHashCode();
    }
}
