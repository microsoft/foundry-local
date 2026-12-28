// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Platform;
using Foundry.Core.Platform.Process;
using NSubstitute;

namespace Foundry.Core.Tests.Platform;

public class MacPlatformServiceTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void ReadClipboardText_UsesPbpasteAndPreservesMultilineText()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("pbpaste", Arg.Any<IReadOnlyList<string>>(), null, 2_000)
            .Returns(new ProcessRunResult(0, "first\nsecond", ""));

        var text = new MacPlatformService(runner).ReadClipboardText();

        Assert.Equal("first\nsecond", text);
        runner.Received(1).TryRun("pbpaste",
            Arg.Is<IReadOnlyList<string>>(args => args.Count == 0), null, 2_000);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReadClipboardText_EmptyHelperOutputReturnsEmptyText()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("pbpaste", Arg.Any<IReadOnlyList<string>>(), null, 2_000)
            .Returns(new ProcessRunResult(0, "", ""));

        var text = new MacPlatformService(runner).ReadClipboardText();

        Assert.Equal(string.Empty, text);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReadClipboardText_MissingHelperReportsUnavailable()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("pbpaste", Arg.Any<IReadOnlyList<string>>(), null, 2_000)
            .Returns((ProcessRunResult?)null);

        Assert.Throws<PlatformNotSupportedException>(
            () => new MacPlatformService(runner).ReadClipboardText());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReadClipboardText_FailedHelperReportsUnavailable()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("pbpaste", Arg.Any<IReadOnlyList<string>>(), null, 2_000)
            .Returns(new ProcessRunResult(1, "", "clipboard unavailable"));

        Assert.Throws<PlatformNotSupportedException>(
            () => new MacPlatformService(runner).ReadClipboardText());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ReadClipboardText_TimedOutHelperReportsUnavailableWithCause()
    {
        var timeout = new TimeoutException(
            "Process 'pbpaste' did not exit within 2000ms.");
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("pbpaste", Arg.Any<IReadOnlyList<string>>(), null, 2_000)
            .Returns(_ => throw timeout);

        var exception = Assert.Throws<PlatformNotSupportedException>(
            () => new MacPlatformService(runner).ReadClipboardText());

        Assert.Contains("pbpaste", exception.Message, StringComparison.Ordinal);
        Assert.Contains("timed out", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Same(timeout, exception.InnerException);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CopyToClipboard_PipesTextToPbcopy()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("pbcopy", Arg.Any<IReadOnlyList<string>>(), "hi", Arg.Any<int>())
            .Returns(new ProcessRunResult(0, "", ""));

        var svc = new MacPlatformService(runner);
        svc.CopyToClipboard("hi");

        runner.Received(1).TryRun("pbcopy", Arg.Is<IReadOnlyList<string>>(a => a.Count == 0), "hi", Arg.Any<int>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetCpuInfo_ParsesSysctlValues()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("sysctl", Arg.Is<IReadOnlyList<string>>(a => a.Count == 2 && a[1] == "machdep.cpu.brand_string"), null, Arg.Any<int>())
            .Returns(new ProcessRunResult(0, "Apple M2 Pro\n", ""));
        runner.TryRun("sysctl", Arg.Is<IReadOnlyList<string>>(a => a.Count == 2 && a[1] == "hw.logicalcpu"), null, Arg.Any<int>())
            .Returns(new ProcessRunResult(0, "10\n", ""));
        runner.TryRun("sysctl", Arg.Is<IReadOnlyList<string>>(a => a.Count == 2 && a[1] == "hw.physicalcpu"), null, Arg.Any<int>())
            .Returns(new ProcessRunResult(0, "10\n", ""));

        var svc = new MacPlatformService(runner);
        var cpu = svc.GetCpuInfo();

        Assert.Equal("Apple M2 Pro", cpu.Name);
        Assert.Equal(10, cpu.LogicalCores);
        Assert.Equal(10, cpu.PhysicalCores);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetGpuInfo_ParsesSystemProfilerOutput()
    {
        var output = """
            Graphics/Displays:

                Apple M2 Pro:

                  Chipset Model: Apple M2 Pro
                  Type: GPU
                  Bus: Built-In
                  Total Number of Cores: 19
                  Vendor: Apple (0x106b)
                  Metal Support: Metal 3
                  VRAM (Total): 16 GB
            """;

        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("system_profiler", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns(new ProcessRunResult(0, output, ""));

        var svc = new MacPlatformService(runner);
        var gpu = svc.GetGpuInfo();

        Assert.Single(gpu.Devices);
        Assert.Equal("Apple M2 Pro", gpu.Devices[0].Name);
        Assert.Equal("Apple (0x106b)", gpu.Devices[0].Vendor);
        Assert.Equal(16L * 1024 * 1024 * 1024, gpu.Devices[0].VideoMemoryBytes);
    }

    [Theory]
    [InlineData("8 GB", 8L * 1024 * 1024 * 1024)]
    [InlineData("1536 MB", 1536L * 1024 * 1024)]
    [InlineData("1.5 GB", (long)(1.5 * 1024 * 1024 * 1024))]
    [InlineData("Dynamic, Max", null)]
    [Trait("Category", "Unit")]
    public void ParseVramBytes_HandlesCommonShapes(string input, long? expected)
    {
        Assert.Equal(expected, MacPlatformService.ParseVramBytes(input));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void OpenBrowser_StartsOpenWithUrl()
    {
        var runner = Substitute.For<IProcessRunner>();
        var svc = new MacPlatformService(runner);

        svc.OpenBrowser("https://example.com");

        runner.Received(1).Start(
            "open",
            Arg.Is<IReadOnlyList<string>>(a => a.Count == 1 && a[0] == "https://example.com"),
            false);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CopyToClipboard_PbcopyNonZeroExit_Throws()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("pbcopy", Arg.Any<IReadOnlyList<string>>(), "x", Arg.Any<int>())
            .Returns(new ProcessRunResult(1, "", "permission denied"));

        var svc = new MacPlatformService(runner);
        var ex = Assert.Throws<PlatformNotSupportedException>(() => svc.CopyToClipboard("x"));
        Assert.Contains("pbcopy", ex.Message, StringComparison.Ordinal);
        Assert.Contains("permission denied", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CopyToClipboard_PbcopyMissing_ThrowsPlatformNotSupported()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("pbcopy", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns((ProcessRunResult?)null);

        var svc = new MacPlatformService(runner);
        var ex = Assert.Throws<PlatformNotSupportedException>(() => svc.CopyToClipboard("x"));
        Assert.Contains("pbcopy", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetMemoryInfo_FallsBackWhenSysctlMissing()
    {
        var runner = Substitute.For<IProcessRunner>();
        runner.TryRun("sysctl", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns((ProcessRunResult?)null);
        runner.TryRun("vm_stat", Arg.Any<IReadOnlyList<string>>(), Arg.Any<string?>(), Arg.Any<int>())
            .Returns((ProcessRunResult?)null);

        var svc = new MacPlatformService(runner);
        var mem = svc.GetMemoryInfo();
        // When sysctl reports nothing, we degrade to GC-based fallback which always returns >= 0.
        Assert.True(mem.TotalBytes > 0);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ParseVmStatAvailableBytes_SumsFreeAndInactivePages()
    {
        var output = """
            Mach Virtual Memory Statistics: (page size of 16384 bytes)
            Pages free:                              1000.
            Pages active:                            5000.
            Pages inactive:                          2000.
            Pages speculative:                         50.
            """;

        var bytes = MacPlatformService.ParseVmStatAvailableBytes(output, 16384);
        Assert.Equal((1000L + 2000L) * 16384L, bytes);
    }
}
