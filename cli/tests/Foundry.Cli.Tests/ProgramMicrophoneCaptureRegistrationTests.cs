// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using Foundry.Core.Platform.Audio;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.Cli.Tests;

public sealed class ProgramMicrophoneCaptureRegistrationTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void ConfigureServices_RegistersPlatformAppropriateMicrophoneCapture()
    {
        using var provider = Program.ConfigureServices();
        var capture = provider.GetRequiredService<IMicrophoneCapture>();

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

    [Fact]
    [Trait("Category", "Unit")]
    public void ConfigureServices_MicrophoneCaptureIsSingleton()
    {
        using var provider = Program.ConfigureServices();
        var a = provider.GetRequiredService<IMicrophoneCapture>();
        var b = provider.GetRequiredService<IMicrophoneCapture>();
        Assert.Same(a, b);
    }
}
