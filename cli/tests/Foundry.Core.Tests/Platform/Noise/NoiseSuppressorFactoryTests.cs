// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Platform;
using Foundry.Core.Platform.Noise;

namespace Foundry.Core.Tests.Platform.Noise;

public class NoiseSuppressorFactoryTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void CreateFor_Windows_ReturnsWindowsImpl()
    {
        if (!OperatingSystem.IsWindows())
        {
            // WindowsNoiseSuppressor only instantiates on Windows; the factory
            // throws PlatformNotSupportedException elsewhere.
            Assert.Throws<PlatformNotSupportedException>(
                () => NoiseSuppressorFactory.CreateFor(PlatformKind.Windows));
            return;
        }
        Assert.IsType<WindowsNoiseSuppressor>(NoiseSuppressorFactory.CreateFor(PlatformKind.Windows));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreateFor_Mac_ReturnsUnixImpl()
    {
        Assert.IsType<UnixNoiseSuppressor>(NoiseSuppressorFactory.CreateFor(PlatformKind.MacOS));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreateFor_Linux_ReturnsUnixImpl()
    {
        Assert.IsType<UnixNoiseSuppressor>(NoiseSuppressorFactory.CreateFor(PlatformKind.Linux));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreateFor_UnknownEnumValue_Throws()
    {
        Assert.Throws<PlatformNotSupportedException>(
            () => NoiseSuppressorFactory.CreateFor((PlatformKind)999));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Create_ReturnsImplementationMatchingCurrentOS()
    {
        var s = NoiseSuppressorFactory.Create();
        if (OperatingSystem.IsWindows())
        {
            Assert.IsType<WindowsNoiseSuppressor>(s);
        }
        else
        {
            Assert.IsType<UnixNoiseSuppressor>(s);
        }
    }
}
