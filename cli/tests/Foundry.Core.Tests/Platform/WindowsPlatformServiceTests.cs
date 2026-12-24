// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using Foundry.Core.Platform;
using Foundry.Core.Platform.Process;
using NSubstitute;

namespace Foundry.Core.Tests.Platform;

public class WindowsPlatformServiceTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void ReadClipboardText_NoUnicodeTextReturnsNullAndClosesClipboard()
    {
        var native = Substitute.For<IWindowsClipboardNative>();
        native.OpenClipboard(nint.Zero).Returns(true);
        native.GetClipboardData(13).Returns(nint.Zero);

        var text = WindowsClipboard.TryReadText(native, _ => { });

        Assert.Null(text);
        native.Received(1).CloseClipboard();
        native.DidNotReceive().GlobalLock(Arg.Any<nint>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReadClipboardText_EmptyUnicodeTextReturnsEmptyAndReleasesClipboard()
    {
        var pointer = Marshal.StringToHGlobalUni(string.Empty);
        try
        {
            var native = Substitute.For<IWindowsClipboardNative>();
            native.OpenClipboard(nint.Zero).Returns(true);
            native.GetClipboardData(13).Returns((nint)42);
            native.GlobalLock((nint)42).Returns(pointer);

            var text = WindowsClipboard.TryReadText(native, _ => { });

            Assert.Equal(string.Empty, text);
            native.Received(1).GlobalUnlock((nint)42);
            native.Received(1).CloseClipboard();
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReadClipboardText_RetriesOpeningClipboardBeforeReading()
    {
        var delays = new List<int>();
        var native = Substitute.For<IWindowsClipboardNative>();
        native.OpenClipboard(nint.Zero).Returns(false, false, true);
        native.GetClipboardData(13).Returns(nint.Zero);

        var text = WindowsClipboard.TryReadText(native, delays.Add);

        Assert.Null(text);
        native.Received(3).OpenClipboard(nint.Zero);
        Assert.Equal(new[] { 10, 10 }, delays);
        native.Received(1).CloseClipboard();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReadClipboardText_ExhaustedOpenRetriesReportsUnavailable()
    {
        var delays = new List<int>();
        var native = Substitute.For<IWindowsClipboardNative>();
        native.OpenClipboard(nint.Zero).Returns(false);

        var exception = Assert.Throws<PlatformNotSupportedException>(
            () => WindowsClipboard.TryReadText(native, delays.Add));

        Assert.Contains("open", exception.Message, StringComparison.OrdinalIgnoreCase);
        native.Received(5).OpenClipboard(nint.Zero);
        Assert.Equal(5, delays.Count);
        native.DidNotReceive().CloseClipboard();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReadClipboardText_GlobalLockFailureReportsUnavailableAndClosesClipboard()
    {
        var native = Substitute.For<IWindowsClipboardNative>();
        native.OpenClipboard(nint.Zero).Returns(true);
        native.GetClipboardData(13).Returns((nint)42);
        native.GlobalLock((nint)42).Returns(nint.Zero);
        native.GetLastError().Returns(5);

        var exception = Assert.Throws<PlatformNotSupportedException>(
            () => WindowsClipboard.TryReadText(native, _ => { }));

        Assert.Contains("lock", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("5", exception.Message, StringComparison.Ordinal);
        Assert.IsType<System.ComponentModel.Win32Exception>(exception.InnerException);
        native.Received(1).CloseClipboard();
        native.DidNotReceive().GlobalUnlock(Arg.Any<nint>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CopyToClipboard_PipesTextToClipExe()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("clip.exe", Arg.Any<IReadOnlyList<string>>(), "hello", Arg.Any<int>())
            .Returns(new ProcessRunResult(0, "", ""));

        var svc = new WindowsPlatformService(runner);
        svc.CopyToClipboard("hello");

        runner.Received(1).TryRun(
            "clip.exe",
            Arg.Is<IReadOnlyList<string>>(a => a.Count == 0),
            "hello",
            Arg.Any<int>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetCpuInfo_ParsesPowerShellCsv()
    {
        var csv = "\"Name\",\"NumberOfCores\",\"NumberOfLogicalProcessors\"\r\n" +
                  "\"Intel(R) Core(TM) i7-1185G7 @ 3.00GHz\",\"4\",\"8\"\r\n";

        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("powershell.exe", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns(new ProcessRunResult(0, csv, ""));

        var svc = new WindowsPlatformService(runner);
        var cpu = svc.GetCpuInfo();

        Assert.Equal("Intel(R) Core(TM) i7-1185G7 @ 3.00GHz", cpu.Name);
        Assert.Equal(4, cpu.PhysicalCores);
        Assert.Equal(8, cpu.LogicalCores);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetCpuInfo_PowerShellMissing_FallsBackToProcessorCount()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("powershell.exe", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns((ProcessRunResult?)null);

        var svc = new WindowsPlatformService(runner);
        var cpu = svc.GetCpuInfo();

        Assert.Equal("Unknown", cpu.Name);
        Assert.Equal(Environment.ProcessorCount, cpu.LogicalCores);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetGpuInfo_ParsesPowerShellCsv()
    {
        var csv = "\"Name\",\"DedicatedVideoMemory\",\"AdapterCompatibility\"\r\n" +
                  "\"NVIDIA GeForce RTX 4090\",\"25769803776\",\"NVIDIA\"\r\n" +
                  "\"Intel(R) UHD Graphics\",\"1073741824\",\"Intel Corporation\"\r\n";

        var devices = WindowsPlatformService.ParseWmiGpuCsv(csv);

        Assert.Equal(2, devices.Count);
        Assert.Equal("NVIDIA GeForce RTX 4090", devices[0].Name);
        Assert.Equal("NVIDIA", devices[0].Vendor);
        Assert.Equal(25769803776L, devices[0].VideoMemoryBytes);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetGpuInfo_ParsesDedicatedVideoMemoryAboveFourGiB()
    {
        var csv = "\"Name\",\"DedicatedVideoMemory\",\"AdapterCompatibility\"\r\n" +
                  "\"NVIDIA RTX PRO 2000 Blackwell Generation Laptop GPU\",\"8589934592\",\"NVIDIA\"\r\n";

        var devices = WindowsPlatformService.ParseWmiGpuCsv(csv);

        Assert.Equal(8589934592L, devices[0].VideoMemoryBytes);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetGpuInfo_NoDevices_ReturnsEmptyList()
    {
        Assert.Empty(WindowsPlatformService.ParseWmiGpuCsv(
            "\"Name\",\"AdapterRAM\",\"AdapterCompatibility\"\r\n"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ParseWmiNpuCsv_RecognizesAllSupportedVendors()
    {
        // Real-world Win32_PnPEntity Name strings observed across AI-PC families.
        var csv = "\"Name\",\"Manufacturer\"\r\n" +
                  "\"Qualcomm(R) Hexagon(TM) NPU\",\"Qualcomm Technologies, Inc.\"\r\n" +
                  "\"Intel(R) AI Boost\",\"Intel Corporation\"\r\n" +
                  "\"AMD XDNA Driver\",\"Advanced Micro Devices, Inc.\"\r\n" +
                  "\"AMD Ryzen AI NPU\",\"Advanced Micro Devices, Inc.\"\r\n";

        var npus = WindowsPlatformService.ParseWmiNpuCsv(csv);

        Assert.Equal(4, npus.Count);
        Assert.Contains(npus, n => n.Name.Contains("Hexagon", StringComparison.Ordinal));
        Assert.Contains(npus, n => n.Name.Contains("AI Boost", StringComparison.Ordinal));
        Assert.Contains(npus, n => n.Name.Contains("XDNA", StringComparison.Ordinal));
        Assert.Contains(npus, n => n.Name.Contains("Ryzen AI", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ParseWmiNpuCsv_DropsRowsThatDoNotMatchKnownNpuPatterns()
    {
        // Defensive: WMI -match upstream is permissive (Where-Object regex is
        // case-insensitive but a future device with "NPU" in an unrelated context
        // shouldn't sneak in). The C# parser re-applies the keyword filter.
        var csv = "\"Name\",\"Manufacturer\"\r\n" +
                  "\"Random USB Device\",\"Acme\"\r\n";

        Assert.Empty(WindowsPlatformService.ParseWmiNpuCsv(csv));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ParseWmiNpuCsv_DeduplicatesByName()
    {
        // The Hexagon driver sometimes surfaces as multiple PnP entries
        // (driver + compute partition); the user only cares about the device.
        var csv = "\"Name\",\"Manufacturer\"\r\n" +
                  "\"Qualcomm(R) Hexagon(TM) NPU\",\"Qualcomm Technologies, Inc.\"\r\n" +
                  "\"Qualcomm(R) Hexagon(TM) NPU\",\"Qualcomm Technologies, Inc.\"\r\n";

        var npus = WindowsPlatformService.ParseWmiNpuCsv(csv);

        Assert.Single(npus);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetNpuInfo_NoDevicesDetected_ReturnsEmptyList()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("powershell.exe", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns(new ProcessRunResult(0, "", ""));

        var svc = new WindowsPlatformService(runner);
        Assert.Empty(svc.GetNpuInfo().Devices);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void OpenBrowser_UsesShellExecuteWithUrl()
    {
        if (!OperatingSystem.IsWindows()) return; // method is [SupportedOSPlatform("windows")]

        var runner = Substitute.For<IProcessRunner>();
        var svc = new WindowsPlatformService(runner);

        svc.OpenBrowser("https://example.com");

        runner.Received(1).Start(
            "https://example.com",
            Arg.Is<IReadOnlyList<string>>(a => a.Count == 0),
            true);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void OpenFileExplorer_StartsExplorerWithPath()
    {
        if (!OperatingSystem.IsWindows()) return;

        var runner = Substitute.For<IProcessRunner>();
        var svc = new WindowsPlatformService(runner);

        svc.OpenFileExplorer(@"C:\Users");

        runner.Received(1).Start(
            "explorer.exe",
            Arg.Is<IReadOnlyList<string>>(a => a.Count == 1 && a[0] == @"C:\Users"),
            false);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CopyToClipboard_ClipExeNonZeroExit_Throws()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("clip.exe", Arg.Any<IReadOnlyList<string>>(), "x", Arg.Any<int>())
            .Returns(new ProcessRunResult(1, "", "Access is denied."));

        var svc = new WindowsPlatformService(runner);
        var ex = Assert.Throws<PlatformNotSupportedException>(() => svc.CopyToClipboard("x"));
        Assert.Contains("clip.exe", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Access is denied.", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CopyToClipboard_ClipExeMissing_ThrowsPlatformNotSupported()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("clip.exe", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns((ProcessRunResult?)null);

        var svc = new WindowsPlatformService(runner);
        var ex = Assert.Throws<PlatformNotSupportedException>(() => svc.CopyToClipboard("x"));
        Assert.Contains("clip.exe", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetMemoryInfo_OnWindows_ReportsPositiveTotal()
    {
        if (!OperatingSystem.IsWindows()) return;

        var svc = new WindowsPlatformService();
        var mem = svc.GetMemoryInfo();
        Assert.True(mem.TotalBytes > 0, "GlobalMemoryStatusEx should report a positive ullTotalPhys.");
        Assert.True(mem.AvailableBytes >= 0);
        Assert.True(mem.AvailableBytes <= mem.TotalBytes);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetDiskInfo_UsesPathArgument()
    {
        if (!OperatingSystem.IsWindows()) return;

        var svc = new WindowsPlatformService();
        var disk = svc.GetDiskInfo(AppContext.BaseDirectory);
        Assert.False(string.IsNullOrEmpty(disk.Path));
        Assert.True(disk.TotalBytes > 0);
    }
}
