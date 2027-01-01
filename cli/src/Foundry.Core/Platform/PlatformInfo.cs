// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Platform;

/// <summary>
/// Information about the host CPU.
/// </summary>
/// <param name="Name">Marketing/processor name (e.g. <c>Intel(R) Core(TM) i7-1185G7</c>).</param>
/// <param name="LogicalCores">Number of logical processors visible to the OS.</param>
/// <param name="PhysicalCores">
/// Number of physical cores when known; <c>0</c> if the platform cannot report it cheaply.
/// </param>
/// <param name="Architecture">Process architecture string (e.g. <c>X64</c>, <c>Arm64</c>).</param>
public sealed record CpuInfo(
    string Name,
    int LogicalCores,
    int PhysicalCores,
    string Architecture);

/// <summary>Information about a single GPU adapter.</summary>
/// <param name="Name">Adapter name (e.g. <c>NVIDIA GeForce RTX 4090</c>).</param>
/// <param name="Vendor">Vendor string when known (e.g. <c>NVIDIA</c>); <c>null</c> otherwise.</param>
/// <param name="VideoMemoryBytes">Dedicated VRAM in bytes when known; <c>null</c> otherwise.</param>
public sealed record GpuDeviceInfo(string Name, string? Vendor, long? VideoMemoryBytes);

/// <summary>Aggregated information about all GPU adapters on the host.</summary>
/// <param name="Devices">Adapters detected on this host. Empty when none are reported.</param>
public sealed record GpuInfo(IReadOnlyList<GpuDeviceInfo> Devices);

/// <summary>Information about a single NPU (neural processing unit) device.</summary>
/// <param name="Name">Device name (e.g. <c>Qualcomm Hexagon NPU</c>, <c>Intel AI Boost</c>, <c>AMD XDNA</c>).</param>
/// <param name="Vendor">Vendor string when known (e.g. <c>Qualcomm</c>, <c>Intel</c>, <c>AMD</c>); <c>null</c> otherwise.</param>
public sealed record NpuDeviceInfo(string Name, string? Vendor);

/// <summary>Aggregated information about all NPU devices on the host.</summary>
/// <param name="Devices">NPU devices detected on this host. Empty when none are reported.</param>
public sealed record NpuInfo(IReadOnlyList<NpuDeviceInfo> Devices);

/// <summary>Coarse system memory snapshot.</summary>
/// <param name="TotalBytes">Total physical memory in bytes.</param>
/// <param name="AvailableBytes">
/// Approximate available memory in bytes (best effort; may be derived from GC memory load
/// rather than a per-process syscall).
/// </param>
public sealed record MemoryInfo(long TotalBytes, long AvailableBytes);

/// <summary>Disk-space snapshot for the volume hosting the CLI's working directory.</summary>
/// <param name="Path">Volume root path used for the measurement.</param>
/// <param name="TotalBytes">Total volume size in bytes.</param>
/// <param name="FreeBytes">Free volume space in bytes.</param>
public sealed record DiskInfo(string Path, long TotalBytes, long FreeBytes);
