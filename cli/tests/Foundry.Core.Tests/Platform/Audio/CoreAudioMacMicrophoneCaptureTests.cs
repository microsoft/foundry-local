// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Platform.Audio;

namespace Foundry.Core.Tests.Platform.Audio;

/// <summary>
/// Unit tests for <see cref="CoreAudioMacMicrophoneCapture"/>. These mirror
/// <see cref="WinMMMicrophoneCaptureTests"/> so the two platform backends
/// stay structurally and behaviourally consistent.
/// </summary>
public class CoreAudioMacMicrophoneCaptureTests
{
    private const string MicrophoneIntegrationEnvVar = "FOUNDRYLOCAL_INTEGRATION_MICROPHONE";

    [Fact]
    [Trait("Category", "Unit")]
    public void CalculateChunkBytes_Pcm16kHzMono100Ms_Is3200()
    {
        var bytes = CoreAudioMacMicrophoneCapture.CalculateChunkBytes(
            MicrophoneCaptureFormat.Pcm16kHz16BitMono, 100);
        Assert.Equal(3200, bytes);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CalculateChunkBytes_StereoDoubles()
    {
        var fmt = new MicrophoneCaptureFormat(16000, 16, 2);
        Assert.Equal(6400, CoreAudioMacMicrophoneCapture.CalculateChunkBytes(fmt, 100));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CalculateChunkBytes_RejectsNonPositiveDuration()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CoreAudioMacMicrophoneCapture.CalculateChunkBytes(MicrophoneCaptureFormat.Pcm16kHz16BitMono, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            CoreAudioMacMicrophoneCapture.CalculateChunkBytes(MicrophoneCaptureFormat.Pcm16kHz16BitMono, -50));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IsSupported_OnMacOSHost_IsTrue_OnNonMacOSHost_IsFalse()
    {
        var capture = new CoreAudioMacMicrophoneCapture();
        Assert.Equal(OperatingSystem.IsMacOS(), capture.IsSupported);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DispatcherMap_AddRemove_IsRoundTrip()
    {
        var instance = new CoreAudioMacMicrophoneCapture();
        var fakeHandle = new IntPtr(0xDEADBEEF);

        Assert.True(CoreAudioMacMicrophoneCapture.TryRegisterHandleForTest(fakeHandle, instance));
        Assert.True(CoreAudioMacMicrophoneCapture.TryGetByHandleForTest(fakeHandle, out var resolved));
        Assert.Same(instance, resolved);

        Assert.True(CoreAudioMacMicrophoneCapture.TryUnregisterHandleForTest(fakeHandle));
        Assert.False(CoreAudioMacMicrophoneCapture.TryGetByHandleForTest(fakeHandle, out _));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DispatcherMap_DuplicateHandle_FailsToRegisterTwice()
    {
        var a = new CoreAudioMacMicrophoneCapture();
        var b = new CoreAudioMacMicrophoneCapture();
        var fakeHandle = new IntPtr(0xCAFEBABE);

        try
        {
            Assert.True(CoreAudioMacMicrophoneCapture.TryRegisterHandleForTest(fakeHandle, a));
            Assert.False(CoreAudioMacMicrophoneCapture.TryRegisterHandleForTest(fakeHandle, b));
            Assert.True(CoreAudioMacMicrophoneCapture.TryGetByHandleForTest(fakeHandle, out var resolved));
            Assert.Same(a, resolved);
        }
        finally
        {
            CoreAudioMacMicrophoneCapture.TryUnregisterHandleForTest(fakeHandle);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StartAsync_OnNonMacOSHost_ThrowsPlatformNotSupported()
    {
        if (OperatingSystem.IsMacOS())
        {
            return; // Behaviour-specific to non-macOS hosts.
        }

        var capture = new CoreAudioMacMicrophoneCapture();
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
    public async Task StartAsync_OnMacOSWithDevice_ProducesAtLeastOnePcmChunk()
    {
        if (Environment.GetEnvironmentVariable(MicrophoneIntegrationEnvVar) != "1")
        {
            return;
        }

        if (!OperatingSystem.IsMacOS())
        {
            return;
        }

        await using var capture = new CoreAudioMacMicrophoneCapture();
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
        catch (Foundry.Core.Errors.FoundryException)
        {
            // No microphone available or TCC denied on the build agent — skip.
            return;
        }

        Assert.True(produced);
    }
}
