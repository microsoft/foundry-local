// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using Foundry.Core.Platform;

namespace Foundry.Core.Tests.Platform;

public class PlatformServiceFactoryTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void CreateFor_Windows_ReturnsWindowsImpl()
    {
        var svc = PlatformServiceFactory.CreateFor(PlatformKind.Windows);
        Assert.IsType<WindowsPlatformService>(svc);
        Assert.Equal("Windows", svc.PlatformName);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreateFor_MacOS_ReturnsMacImpl()
    {
        var svc = PlatformServiceFactory.CreateFor(PlatformKind.MacOS);
        Assert.IsType<MacPlatformService>(svc);
        Assert.Equal("macOS", svc.PlatformName);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreateFor_Linux_ReturnsLinuxImpl()
    {
        var svc = PlatformServiceFactory.CreateFor(PlatformKind.Linux);
        Assert.IsType<LinuxPlatformService>(svc);
        Assert.Equal("Linux", svc.PlatformName);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreateFor_UnknownEnumValue_Throws()
    {
        Assert.Throws<PlatformNotSupportedException>(
            () => PlatformServiceFactory.CreateFor((PlatformKind)999));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Create_ReturnsImplementationMatchingCurrentOS()
    {
        var svc = PlatformServiceFactory.Create();

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Assert.IsType<WindowsPlatformService>(svc);
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            Assert.IsType<MacPlatformService>(svc);
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            Assert.IsType<LinuxPlatformService>(svc);
        }
        else
        {
            Assert.Fail($"Unsupported test host OS: {RuntimeInformation.OSDescription}");
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetCurrentPlatform_MatchesRuntimeInformation()
    {
        var detected = PlatformServiceFactory.GetCurrentPlatform();

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Assert.Equal(PlatformKind.Windows, detected);
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            Assert.Equal(PlatformKind.MacOS, detected);
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            Assert.Equal(PlatformKind.Linux, detected);
        }
        else
        {
            Assert.Fail($"Unsupported test host OS: {RuntimeInformation.OSDescription}");
        }
    }
}
