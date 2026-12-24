// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Cli.Commands.Diagnostics;

internal sealed record class DiagnosticsReport
{
    public required SystemDiagnosticsSection System { get; init; }
    public required ServiceDiagnosticsSection Service { get; init; }
    public required ModelDiagnosticsSection Models { get; init; }
    public required ConnectivityDiagnosticsSection Connectivity { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();
    public bool? CopiedToClipboard { get; init; }
}

internal sealed class SystemDiagnosticsSection
{
    public required string OperatingSystem { get; init; }
    public required string Architecture { get; init; }
    public required string DotNet { get; init; }
    public required string Cpu { get; init; }
    public required int LogicalCores { get; init; }
    public int? PhysicalCores { get; init; }
    public IReadOnlyList<GpuDiagnosticsItem> Gpus { get; init; } = Array.Empty<GpuDiagnosticsItem>();
    public IReadOnlyList<NpuDiagnosticsItem> Npus { get; init; } = Array.Empty<NpuDiagnosticsItem>();
    public double? GpuUtilizationPercent { get; init; }
    public long TotalMemoryBytes { get; init; }
    public long AvailableMemoryBytes { get; init; }
    public required string DiskPath { get; init; }
    public long DiskTotalBytes { get; init; }
    public long DiskFreeBytes { get; init; }
}

internal sealed class GpuDiagnosticsItem
{
    public required string Name { get; init; }

    // Vendor and VideoMemoryBytes are populated on Windows (WMI) but commonly
    // null on macOS/Linux. Emit them in JSON regardless so consumers don't have
    // to detect the host platform to know whether the field is "missing" or
    // "unknown".
    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Vendor { get; init; }

    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public long? VideoMemoryBytes { get; init; }
}

internal sealed class NpuDiagnosticsItem
{
    public required string Name { get; init; }

    [JsonInclude]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Vendor { get; init; }
}

internal sealed class ServiceDiagnosticsSection
{
    public required string State { get; init; }
    public bool Ready { get; init; }
    public string? Diagnostic { get; init; }
    public IReadOnlyList<string> WebUrls { get; init; } = Array.Empty<string>();
    public string? CliVersion { get; init; }
    public string? DaemonVersion { get; init; }
    public int? ProtocolVersion { get; init; }
    public string? SdkPackageVersion { get; init; }
    public string? RuntimePackageVersion { get; init; }
    public string? OrtPackageVersion { get; init; }
    public string? OrtGenAiPackageVersion { get; init; }

    // Canonical native versions. Omitted from JSON when no native evidence is
    // available — never emitted as a fabricated package version.
    public string? NativeRuntimeVersion { get; init; }

    public string? NativeOrtVersion { get; init; }

    // Legacy aliases kept in JSON for backward compatibility.
    public string? FoundryLocalSdkVersion { get; init; }
    public string? FoundryLocalRuntimeVersion { get; init; }
    public string? FoundryLocalCoreVersion { get; init; }
    public string? OrtVersion { get; init; }
    public string? OrtGenAiVersion { get; init; }
}

internal sealed class DiagnosticsTableRow
{
    public required string Section { get; init; }
    public required string Metric { get; init; }
    public required string Value { get; init; }
}

internal sealed class ModelDiagnosticsSection
{
    public int? Available { get; init; }
    public int? Loaded { get; init; }
    public int? Cached { get; init; }
}

internal sealed class ConnectivityDiagnosticsSection
{
    public bool LocalServiceReachable { get; init; }
    public bool? ModelRegistryReachable { get; init; }
}

internal sealed class ReportCommandResponse
{
    public required bool Success { get; init; }
    public required string Message { get; init; }
    public required string Body { get; init; }
    public required bool OpenedBrowser { get; init; }
    public required bool CopiedToClipboard { get; init; }
    public string? Url { get; init; }
}

[JsonSourceGenerationOptions(
    WriteIndented = false,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(DiagnosticsReport))]
[JsonSerializable(typeof(ReportCommandResponse))]
internal partial class DiagnosticsJsonContext : JsonSerializerContext
{
}
