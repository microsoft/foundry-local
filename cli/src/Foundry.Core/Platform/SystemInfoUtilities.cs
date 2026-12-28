// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Platform;

/// <summary>
/// Cross-platform helpers for memory and disk snapshots that share a single managed
/// implementation across Windows / macOS / Linux platform services.
/// </summary>
internal static class SystemInfoUtilities
{
    /// <summary>
    /// Best-effort memory snapshot derived from <see cref="GC.GetGCMemoryInfo"/>.
    /// Used as a fallback when a per-platform syscall (<c>GlobalMemoryStatusEx</c>,
    /// <c>sysctl</c>, <c>/proc/meminfo</c>) is unavailable or fails. The runtime exposes
    /// process-cgroup-aware totals here, so the values reflect runtime perspective
    /// rather than true host physical memory — prefer the per-platform implementations
    /// for diagnostics and model-fit decisions.
    /// </summary>
    public static MemoryInfo GetGcMemoryInfoFallback()
    {
        var info = GC.GetGCMemoryInfo();
        var total = info.TotalAvailableMemoryBytes;
        var available = Math.Max(0L, total - info.MemoryLoadBytes);
        return new MemoryInfo(total, available);
    }

    /// <summary>
    /// Disk-space snapshot for the volume hosting <paramref name="path"/>. When
    /// <paramref name="path"/> is <c>null</c>, empty, or cannot be rooted, falls back to
    /// the OS default volume (<c>C:\</c> on Windows, <c>/</c> elsewhere).
    /// </summary>
    public static DiskInfo GetDiskInfo(string? path)
    {
        var basePath = string.IsNullOrEmpty(path) ? AppContext.BaseDirectory : path;
        var root = Path.GetPathRoot(basePath);
        if (string.IsNullOrEmpty(root))
        {
            root = OperatingSystem.IsWindows() ? "C:\\" : "/";
        }

        try
        {
            var drive = new DriveInfo(root);
            return new DiskInfo(drive.Name, drive.TotalSize, drive.AvailableFreeSpace);
        }
        catch (ArgumentException)
        {
            return new DiskInfo(root, 0, 0);
        }
        catch (DriveNotFoundException)
        {
            return new DiskInfo(root, 0, 0);
        }
        catch (IOException)
        {
            return new DiskInfo(root, 0, 0);
        }
        catch (UnauthorizedAccessException)
        {
            // Sandboxed/restricted environments may deny DriveInfo property access.
            return new DiskInfo(root, 0, 0);
        }
        catch (System.Security.SecurityException)
        {
            return new DiskInfo(root, 0, 0);
        }
    }
}
