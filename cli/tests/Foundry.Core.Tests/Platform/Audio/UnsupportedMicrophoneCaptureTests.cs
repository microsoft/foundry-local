// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.InteropServices;
using Foundry.Core.Errors;
using Foundry.Core.Platform.Audio;

namespace Foundry.Core.Tests.Platform.Audio;

public class UnsupportedMicrophoneCaptureTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void IsSupported_IsFalse()
    {
        var capture = new UnsupportedMicrophoneCapture("Linux");
        Assert.False(capture.IsSupported);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StartAsync_ThrowsFoundryException_WithPlatformNeutralMessage()
    {
        var capture = new UnsupportedMicrophoneCapture("Linux");

        var ex = await Assert.ThrowsAsync<FoundryException>(async () =>
        {
            await foreach (var _ in capture.StartAsync(
                MicrophoneCaptureFormat.Pcm16kHz16BitMono, 100, CancellationToken.None))
            {
            }
        });

        // Wording must NOT name an OS — the user sees the same message on
        // every published platform.
        Assert.DoesNotContain("Windows", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Linux", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("macOS", ex.Message, StringComparison.Ordinal);
        Assert.NotNull(ex.Hint);
        Assert.DoesNotContain("Windows", ex.Hint!, StringComparison.Ordinal);
        Assert.DoesNotContain("Linux", ex.Hint!, StringComparison.Ordinal);
        Assert.DoesNotContain("macOS", ex.Hint!, StringComparison.Ordinal);
        Assert.Contains("/add", ex.Hint!, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StartAsync_ThrowsFoundryException_WhenConstructedWithoutOsLabel()
    {
        // Default ctor — the message must still be platform-neutral.
        var capture = new UnsupportedMicrophoneCapture();
        var ex = await Assert.ThrowsAsync<FoundryException>(async () =>
        {
            await foreach (var _ in capture.StartAsync(
                MicrophoneCaptureFormat.Pcm16kHz16BitMono, 100, CancellationToken.None))
            {
            }
        });

        Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        Assert.NotEqual(ErrorCode.Cancelled, ex.ErrorCode);
        Assert.DoesNotContain("Windows", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Linux", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("macOS", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisposeAsync_IsSafeToCallMultipleTimes()
    {
        var capture = new UnsupportedMicrophoneCapture("macOS");
        await capture.DisposeAsync();
        await capture.DisposeAsync();
    }
}
