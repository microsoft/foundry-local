// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Platform.Audio;

namespace Foundry.Core.Tests.Platform.Audio;

public class WinMMMicrophoneCaptureTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void CalculateChunkBytes_Pcm16kHzMono100Ms_Is3200()
    {
        var bytes = WinMMMicrophoneCapture.CalculateChunkBytes(
            MicrophoneCaptureFormat.Pcm16kHz16BitMono, 100);
        Assert.Equal(3200, bytes);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CalculateChunkBytes_StereoDoubles()
    {
        var fmt = new MicrophoneCaptureFormat(16000, 16, 2);
        Assert.Equal(6400, WinMMMicrophoneCapture.CalculateChunkBytes(fmt, 100));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CalculateChunkBytes_RejectsNonPositiveDuration()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            WinMMMicrophoneCapture.CalculateChunkBytes(MicrophoneCaptureFormat.Pcm16kHz16BitMono, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            WinMMMicrophoneCapture.CalculateChunkBytes(MicrophoneCaptureFormat.Pcm16kHz16BitMono, -50));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Pcm16kHz16BitMono_Constants_AreCorrect()
    {
        var fmt = MicrophoneCaptureFormat.Pcm16kHz16BitMono;
        Assert.Equal(16000, fmt.SampleRate);
        Assert.Equal(16, fmt.BitsPerSample);
        Assert.Equal(1, fmt.Channels);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IsSupported_OnWindowsHost_IsTrue_OnNonWindowsHost_IsFalse()
    {
        var capture = new WinMMMicrophoneCapture();
        Assert.Equal(OperatingSystem.IsWindows(), capture.IsSupported);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DispatcherMap_AddRemove_IsRoundTrip()
    {
        var instance = new WinMMMicrophoneCapture();
        var fakeHandle = new IntPtr(0xDEADBEEF);

        Assert.True(WinMMMicrophoneCapture.TryRegisterHandleForTest(fakeHandle, instance));
        Assert.True(WinMMMicrophoneCapture.TryGetByHandleForTest(fakeHandle, out var resolved));
        Assert.Same(instance, resolved);

        Assert.True(WinMMMicrophoneCapture.TryUnregisterHandleForTest(fakeHandle));
        Assert.False(WinMMMicrophoneCapture.TryGetByHandleForTest(fakeHandle, out _));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DispatcherMap_DuplicateHandle_FailsToRegisterTwice()
    {
        var a = new WinMMMicrophoneCapture();
        var b = new WinMMMicrophoneCapture();
        var fakeHandle = new IntPtr(0xCAFEBABE);

        try
        {
            Assert.True(WinMMMicrophoneCapture.TryRegisterHandleForTest(fakeHandle, a));
            Assert.False(WinMMMicrophoneCapture.TryRegisterHandleForTest(fakeHandle, b));
            Assert.True(WinMMMicrophoneCapture.TryGetByHandleForTest(fakeHandle, out var resolved));
            Assert.Same(a, resolved);
        }
        finally
        {
            WinMMMicrophoneCapture.TryUnregisterHandleForTest(fakeHandle);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StartAsync_OnNonWindowsHost_ThrowsPlatformNotSupported()
    {
        if (OperatingSystem.IsWindows())
        {
            return; // Behaviour-specific to non-Windows hosts.
        }

        var capture = new WinMMMicrophoneCapture();
        await Assert.ThrowsAsync<PlatformNotSupportedException>(async () =>
        {
            await foreach (var _ in capture.StartAsync(
                MicrophoneCaptureFormat.Pcm16kHz16BitMono, 100, CancellationToken.None))
            {
            }
        });
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task StartAsync_OnWindowsWithDevice_ProducesAtLeastOnePcmChunk()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        if (WinMMMicrophoneCapture.GetDeviceCount() == 0)
        {
            return; // No microphone available on the build agent.
        }

        await using var capture = new WinMMMicrophoneCapture();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var produced = false;
        try
        {
            await foreach (var chunk in capture.StartAsync(
                MicrophoneCaptureFormat.Pcm16kHz16BitMono, 100, cts.Token))
            {
                if (chunk.Length > 0)
                {
                    produced = true;
                    cts.Cancel();
                }
            }
        }
        catch (OperationCanceledException) { /* expected */ }

        Assert.True(produced);
    }
}
