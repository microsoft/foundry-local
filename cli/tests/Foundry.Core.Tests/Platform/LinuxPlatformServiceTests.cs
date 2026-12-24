// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Platform;
using Foundry.Core.Platform.Process;
using NSubstitute;

namespace Foundry.Core.Tests.Platform;

public class LinuxPlatformServiceTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void ReadClipboardText_FallsBackToXclipWhenWaylandIsUnavailable()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("wl-paste", Arg.Any<IReadOnlyList<string>>(), null, 2_000)
            .Returns(new ProcessRunResult(1, "", "no Wayland display"));
        runner.TryRun("xclip", Arg.Any<IReadOnlyList<string>>(), null, 2_000)
            .Returns(new ProcessRunResult(0, "line 1\nline 2", ""));

        var text = new LinuxPlatformService(runner, Substitute.For<IFileSystemReader>())
            .ReadClipboardText();

        Assert.Equal("line 1\nline 2", text);
        runner.Received(1).TryRun("xclip",
            Arg.Is<IReadOnlyList<string>>(args => args.SequenceEqual(new[] { "-selection", "clipboard", "-out" })),
            null, 2_000);
        runner.DidNotReceive().TryRun("xsel",
            Arg.Any<IReadOnlyList<string>>(), null, Arg.Any<int>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReadClipboardText_EmptyHelperOutputReturnsEmptyText()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("wl-paste", Arg.Any<IReadOnlyList<string>>(), null, 2_000)
            .Returns(new ProcessRunResult(0, "", ""));

        var text = new LinuxPlatformService(runner, Substitute.For<IFileSystemReader>())
            .ReadClipboardText();

        Assert.Equal(string.Empty, text);
        runner.DidNotReceive().TryRun(
            "xclip",
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<string?>(),
            Arg.Any<int>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReadClipboardText_NoHelpersReportsUnavailable()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), null, 2_000)
            .Returns((ProcessRunResult?)null);

        Assert.Throws<PlatformNotSupportedException>(() =>
            new LinuxPlatformService(runner, Substitute.For<IFileSystemReader>())
                .ReadClipboardText());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReadClipboardText_FallsBackToXselAfterFailedWaylandAndMissingXclip()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("wl-paste", Arg.Any<IReadOnlyList<string>>(), null, 2_000)
            .Returns(new ProcessRunResult(1, "", "Wayland unavailable"));
        runner.TryRun("xsel", Arg.Any<IReadOnlyList<string>>(), null, 2_000)
            .Returns(new ProcessRunResult(0, "clipboard contents", ""));

        var text = new LinuxPlatformService(runner, Substitute.For<IFileSystemReader>())
            .ReadClipboardText();

        Assert.Equal("clipboard contents", text);
        runner.Received(1).TryRun("wl-paste",
            Arg.Is<IReadOnlyList<string>>(args => args.SequenceEqual(new[] { "--no-newline" })),
            null, 2_000);
        runner.Received(1).TryRun("xsel",
            Arg.Is<IReadOnlyList<string>>(args => args.SequenceEqual(new[] { "--clipboard", "--output" })),
            null, 2_000);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReadClipboardText_FallsBackAfterTimedOutWaylandHelper()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("wl-paste", Arg.Any<IReadOnlyList<string>>(), null, 2_000)
            .Returns(_ => throw new TimeoutException("clipboard reader timed out"));
        runner.TryRun("xclip", Arg.Any<IReadOnlyList<string>>(), null, 2_000)
            .Returns(new ProcessRunResult(0, "clipboard contents", ""));

        var text = new LinuxPlatformService(runner, Substitute.For<IFileSystemReader>())
            .ReadClipboardText();

        Assert.Equal("clipboard contents", text);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CopyToClipboard_PrefersWlCopyWhenAvailable()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("wl-copy", Arg.Any<IReadOnlyList<string>>(), "hi", Arg.Any<int>())
            .Returns(new ProcessRunResult(0, "", ""));

        var svc = new LinuxPlatformService(runner, Substitute.For<IFileSystemReader>());
        svc.CopyToClipboard("hi");

        runner.Received(1).TryRun("wl-copy", Arg.Any<IReadOnlyList<string>>(), "hi", Arg.Any<int>());
        runner.DidNotReceive().TryRun("xclip", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CopyToClipboard_FallsThroughToXselWhenWlAndXclipMissing()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("wl-copy", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns((ProcessRunResult?)null);
        runner.TryRun("xclip", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns((ProcessRunResult?)null);
        runner.TryRun("xsel", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns(new ProcessRunResult(0, "", ""));

        var svc = new LinuxPlatformService(runner, Substitute.For<IFileSystemReader>());
        svc.CopyToClipboard("hi");

        runner.Received(1).TryRun("xsel", Arg.Any<IReadOnlyList<string>>(), "hi", Arg.Any<int>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CopyToClipboard_NoToolsAvailable_Throws()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns((ProcessRunResult?)null);

        var svc = new LinuxPlatformService(runner, Substitute.For<IFileSystemReader>());

        Assert.Throws<PlatformNotSupportedException>(() => svc.CopyToClipboard("hi"));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetCpuInfo_ParsesProcCpuInfo()
    {
        var content = """
            processor	: 0
            vendor_id	: GenuineIntel
            model name	: Intel(R) Xeon(R) CPU E5-2670
            physical id	: 0
            core id		: 0
            cpu cores	: 8

            processor	: 1
            vendor_id	: GenuineIntel
            model name	: Intel(R) Xeon(R) CPU E5-2670
            physical id	: 0
            core id		: 1
            cpu cores	: 8

            processor	: 2
            vendor_id	: GenuineIntel
            model name	: Intel(R) Xeon(R) CPU E5-2670
            physical id	: 0
            core id		: 0
            cpu cores	: 8

            """;

        var files = Substitute.For<IFileSystemReader>();
        files.TryReadAllText("/proc/cpuinfo").Returns(content);

        var svc = new LinuxPlatformService(Substitute.For<IProcessRunner>(), files);
        var cpu = svc.GetCpuInfo();

        Assert.Equal("Intel(R) Xeon(R) CPU E5-2670", cpu.Name);
        Assert.Equal(3, cpu.LogicalCores);
        // Two unique (physicalId, coreId) pairs: (0,0) and (0,1).
        Assert.Equal(2, cpu.PhysicalCores);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetCpuInfo_ProcCpuInfoMissing_ReturnsUnknown()
    {
        var files = Substitute.For<IFileSystemReader>();
        files.TryReadAllText("/proc/cpuinfo").Returns((string?)null);

        var svc = new LinuxPlatformService(Substitute.For<IProcessRunner>(), files);
        var cpu = svc.GetCpuInfo();

        Assert.Equal("Unknown", cpu.Name);
        Assert.Equal(Environment.ProcessorCount, cpu.LogicalCores);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetGpuInfo_ParsesLspciVgaLines()
    {
        var output = """
            00:02.0 "VGA compatible controller" "Intel Corporation" "UHD Graphics 620" -r07 "Dell" "Device 081f"
            01:00.0 "3D controller" "NVIDIA Corporation" "GP108M [GeForce MX150]" -ra1 "Dell" "Device 081f"
            02:00.0 "Network controller" "Intel Corporation" "Wireless 8265 / 8275"
            """;

        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("lspci", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns(new ProcessRunResult(0, output, ""));

        var svc = new LinuxPlatformService(runner, Substitute.For<IFileSystemReader>());
        var gpu = svc.GetGpuInfo();

        Assert.Equal(2, gpu.Devices.Count);
        Assert.Equal("UHD Graphics 620", gpu.Devices[0].Name);
        Assert.Equal("Intel Corporation", gpu.Devices[0].Vendor);
        Assert.Equal("GP108M [GeForce MX150]", gpu.Devices[1].Name);
        Assert.Equal("NVIDIA Corporation", gpu.Devices[1].Vendor);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetGpuInfo_QueriesNvidiaMemoryOnlyWhenNvidiaIsPresent()
    {
        var output = "0000:01:00.0 \"3D controller\" \"NVIDIA Corporation\" \"GeForce RTX 4090\"\n";
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("lspci", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns(new ProcessRunResult(0, output, ""));
        runner.TryRun("nvidia-smi", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns(new ProcessRunResult(0, "00000000:01:00.0, GeForce RTX 4090, 24576\n", ""));

        var svc = new LinuxPlatformService(runner, Substitute.For<IFileSystemReader>());
        var gpu = svc.GetGpuInfo();

        Assert.Equal(24576L * 1024 * 1024, gpu.Devices[0].VideoMemoryBytes);
        runner.Received(1).TryRun("nvidia-smi", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetGpuInfo_ReadsDriVramForNonNvidiaGpu()
    {
        var output = "03:00.0 \"VGA compatible controller\" \"AMD\" \"Radeon RX 6800\"\n";
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("lspci", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns(new ProcessRunResult(0, output, ""));
        var files = Substitute.For<IFileSystemReader>();
        files.TryReadAllText("/sys/bus/pci/devices/0000:03:00.0/mem_info_vram_total").Returns("17179869184\n");

        var svc = new LinuxPlatformService(runner, files);
        var gpu = svc.GetGpuInfo();

        Assert.Equal(17179869184L, gpu.Devices[0].VideoMemoryBytes);
        runner.DidNotReceive().TryRun("nvidia-smi", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetGpuInfo_UsesNvidiaSmiWhenLspciDoesNotExposeGpu()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("lspci", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns(new ProcessRunResult(0, "", ""));
        runner.TryRun("nvidia-smi", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns(new ProcessRunResult(0, "00000000:00:01.0, NVIDIA A10, 24576\n", ""));

        var svc = new LinuxPlatformService(runner, Substitute.For<IFileSystemReader>());
        var gpu = svc.GetGpuInfo();

        Assert.Single(gpu.Devices);
        Assert.Equal("NVIDIA A10", gpu.Devices[0].Name);
        Assert.Equal(24576L * 1024 * 1024, gpu.Devices[0].VideoMemoryBytes);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void OpenBrowser_StartsXdgOpenWithUrl()
    {
        var runner = Substitute.For<IProcessRunner>();
        var svc = new LinuxPlatformService(runner, Substitute.For<IFileSystemReader>());

        svc.OpenBrowser("https://example.com");

        runner.Received(1).Start(
            "xdg-open",
            Arg.Is<IReadOnlyList<string>>(a => a.Count == 1 && a[0] == "https://example.com"),
            false);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CopyToClipboard_AllToolsPresentButFailing_ThrowsWithLastStderr()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("wl-copy", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns(new ProcessRunResult(1, "", "wayland not found"));
        runner.TryRun("xclip", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns(new ProcessRunResult(1, "", "no display"));
        runner.TryRun("xsel", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns(new ProcessRunResult(2, "", "x connection refused"));

        var svc = new LinuxPlatformService(runner, Substitute.For<IFileSystemReader>());
        var ex = Assert.Throws<PlatformNotSupportedException>(() => svc.CopyToClipboard("hi"));
        // Should mention the last tool that failed (xsel) and its stderr.
        Assert.Contains("xsel", ex.Message, StringComparison.Ordinal);
        Assert.Contains("x connection refused", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CopyToClipboard_FirstToolFailsButSecondSucceeds_DoesNotThrow()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("wl-copy", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns(new ProcessRunResult(1, "", "no wayland"));
        runner.TryRun("xclip", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns(new ProcessRunResult(0, "", ""));

        var svc = new LinuxPlatformService(runner, Substitute.For<IFileSystemReader>());
        svc.CopyToClipboard("hi"); // no throw
        runner.Received(1).TryRun("xclip", Arg.Any<IReadOnlyList<string>>(), "hi", Arg.Any<int>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetMemoryInfo_ParsesProcMeminfo()
    {
        var content = """
            MemTotal:       16384000 kB
            MemFree:         1024000 kB
            MemAvailable:    8192000 kB
            Buffers:           65536 kB
            """;

        var files = Substitute.For<IFileSystemReader>();
        files.TryReadAllText("/proc/meminfo").Returns(content);

        var svc = new LinuxPlatformService(Substitute.For<IProcessRunner>(), files);
        var mem = svc.GetMemoryInfo();
        Assert.Equal(16384000L * 1024L, mem.TotalBytes);
        Assert.Equal(8192000L * 1024L, mem.AvailableBytes);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetMemoryInfo_ProcMeminfoMissing_FallsBackToGc()
    {
        var files = Substitute.For<IFileSystemReader>();
        files.TryReadAllText("/proc/meminfo").Returns((string?)null);

        var svc = new LinuxPlatformService(Substitute.For<IProcessRunner>(), files);
        var mem = svc.GetMemoryInfo();
        // GC fallback always reports a positive total.
        Assert.True(mem.TotalBytes > 0);
    }
}
