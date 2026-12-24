// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using Foundry.Core.Platform;
using Foundry.Core.Platform.Audio;

namespace Foundry.Core.Tests.Platform.Audio;

public class MicrophoneCaptureFactoryTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void CreateFor_Windows_ReturnsWinMMImpl()
    {
        var capture = MicrophoneCaptureFactory.CreateFor(PlatformKind.Windows);
        Assert.IsType<WinMMMicrophoneCapture>(capture);
        Assert.Equal(OperatingSystem.IsWindows(), capture.IsSupported);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreateFor_MacOS_ReturnsCoreAudioImpl()
    {
        var capture = MicrophoneCaptureFactory.CreateFor(PlatformKind.MacOS);
        Assert.IsType<CoreAudioMacMicrophoneCapture>(capture);
        Assert.Equal(OperatingSystem.IsMacOS(), capture.IsSupported);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreateFor_Linux_ReturnsUnsupported()
    {
        var capture = MicrophoneCaptureFactory.CreateFor(PlatformKind.Linux);
        Assert.IsType<UnsupportedMicrophoneCapture>(capture);
        Assert.False(capture.IsSupported);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Create_ReturnsImplementationMatchingCurrentOS()
    {
        var capture = MicrophoneCaptureFactory.Create();

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            Assert.IsType<WinMMMicrophoneCapture>(capture);
            Assert.True(capture.IsSupported);
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            Assert.IsType<CoreAudioMacMicrophoneCapture>(capture);
            Assert.True(capture.IsSupported);
        }
        else
        {
            Assert.IsType<UnsupportedMicrophoneCapture>(capture);
            Assert.False(capture.IsSupported);
        }
    }
}
