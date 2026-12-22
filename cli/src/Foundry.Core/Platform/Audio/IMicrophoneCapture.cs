// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Platform.Audio;

/// <summary>
/// Microphone capture abstraction. Yields PCM audio chunks from the host's default
/// capture device until cancellation. Implementations are platform-conditional and
/// selected at composition time by <see cref="MicrophoneCaptureFactory"/>.
/// </summary>
/// <remarks>
/// <para>
/// Single-call lifecycle: callers invoke <see cref="StartAsync"/>, iterate the
/// returned async sequence, and cancel the token to stop. Cancellation IS the stop
/// signal; there is no separate stop method. The async enumerator drains any
/// trailing PCM the device returns after stop before completing, so consumers do
/// not lose audio captured between the cancellation and the device shutdown.
/// </para>
/// <para>
/// Each yielded chunk is owned by the caller — implementations MUST NOT reuse
/// buffers across yields. Internal buffering is bounded so a slow consumer cannot
/// cause unbounded growth; on overflow the oldest chunks are dropped.
/// </para>
/// <para>
/// Resolving an instance from DI is cheap and side-effect-free: native interop
/// is deferred to the first <see cref="StartAsync"/> call so command paths that
/// never record (e.g. <c>--help</c>, <c>config</c>) pay no cost.
/// </para>
/// </remarks>
public interface IMicrophoneCapture : IAsyncDisposable
{
    /// <summary>
    /// True when the current OS/runtime has a working capture implementation.
    /// When false, <see cref="StartAsync"/> always throws.
    /// </summary>
    bool IsSupported { get; }

    /// <summary>
    /// Opens the host's default capture device with the requested PCM
    /// <paramref name="format"/> and starts producing chunks roughly
    /// <paramref name="chunkMilliseconds"/> long. The sequence completes when
    /// <paramref name="cancellationToken"/> is signalled, after the
    /// implementation has drained any pending audio.
    /// </summary>
    /// <exception cref="System.PlatformNotSupportedException">
    /// Thrown by implementations that detect they are running on an OS they
    /// cannot support at runtime (defensive; <see cref="IsSupported"/> should
    /// already be false in that case).
    /// </exception>
    IAsyncEnumerable<ReadOnlyMemory<byte>> StartAsync(
        MicrophoneCaptureFormat format,
        int chunkMilliseconds,
        CancellationToken cancellationToken);
}

/// <summary>
/// PCM capture format: sample rate (Hz), bits per sample, and channel count.
/// Implementations target 16 kHz / 16-bit / mono — the SDK's live transcription
/// wire format. <see cref="Pcm16kHz16BitMono"/> is the canonical preset.
/// </summary>
public sealed record MicrophoneCaptureFormat(int SampleRate, int BitsPerSample, int Channels)
{
    /// <summary>16 kHz, 16-bit, mono PCM — the live transcription wire format.</summary>
    public static MicrophoneCaptureFormat Pcm16kHz16BitMono { get; } = new(16000, 16, 1);
}
