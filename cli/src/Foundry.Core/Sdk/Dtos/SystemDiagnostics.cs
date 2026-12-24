// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk.Dtos;

/// <summary>
/// System diagnostics emitted by <c>foundry status</c>. Populated from the
/// platform service and the SDK; left here so the SDK abstraction has a stable
/// home for the type even though the gathering code lives elsewhere.
/// </summary>
public sealed class SystemDiagnostics
{
    public string? OperatingSystem { get; init; }
    public string? Architecture { get; init; }
    public string? CpuName { get; init; }
    public string? GpuName { get; init; }
    public long? TotalMemoryBytes { get; init; }
    public long? AvailableMemoryBytes { get; init; }
    public string? FoundrySdkVersion { get; init; }
    public ServerStatus? Server { get; init; }
}
