// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Platform;

namespace Foundry.Core.Tests.Platform;

public class PlatformInfoTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Records_AreValueEqual()
    {
        var a = new CpuInfo("Intel", 16, 8, "X64");
        var b = new CpuInfo("Intel", 16, 8, "X64");
        Assert.Equal(a, b);

        var gpu1 = new GpuInfo(new[] { new GpuDeviceInfo("RTX", "NVIDIA", 24L * 1024 * 1024 * 1024) });
        var gpu2 = new GpuInfo(new[] { new GpuDeviceInfo("RTX", "NVIDIA", 24L * 1024 * 1024 * 1024) });
        // Records compare by reference for IReadOnlyList<>; assert at least the device value-equals.
        Assert.Equal(gpu1.Devices[0], gpu2.Devices[0]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void SystemInfoUtilities_ReturnsSensibleSnapshots()
    {
        var mem = SystemInfoUtilities.GetGcMemoryInfoFallback();
        Assert.True(mem.TotalBytes > 0, "TotalBytes should be reported by GC.GetGCMemoryInfo()");
        Assert.True(mem.AvailableBytes >= 0);
        Assert.True(mem.AvailableBytes <= mem.TotalBytes);

        var disk = SystemInfoUtilities.GetDiskInfo(AppContext.BaseDirectory);
        Assert.False(string.IsNullOrEmpty(disk.Path));
        // We don't assert specific sizes — even empty DriveInfo returns non-negative numbers.
        Assert.True(disk.TotalBytes >= 0);
        Assert.True(disk.FreeBytes >= 0);
    }
}
