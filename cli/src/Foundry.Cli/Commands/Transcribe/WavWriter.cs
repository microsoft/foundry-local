// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Buffers.Binary;
using System.Text;

namespace Foundry.Cli.Commands.Transcribe;

/// <summary>
/// Writes a 44-byte RIFF/WAVE header followed by raw PCM data to a
/// destination stream. Used by the file-mode capture path: PCM samples
/// from the microphone are buffered, wrapped as a WAV temp file, then
/// fed to <see cref="Foundry.Core.Sdk.IAudioService.StreamFileAsync"/>
/// for models (e.g. whisper) that don't support live PCM streaming.
/// </summary>
internal static class WavWriter
{
    /// <summary>
    /// Writes a 44-byte RIFF/WAVE header followed by raw PCM data.
    /// Standard PCM format only (no compression). Assumes little-endian
    /// platform (.NET ships only on LE platforms).
    /// </summary>
    public static async Task WriteAsync(
        Stream destination,
        ReadOnlyMemory<byte> pcm,
        int sampleRate,
        int channels,
        int bitsPerSample,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(sampleRate);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(channels);
        if (bitsPerSample <= 0 || bitsPerSample % 8 != 0)
            throw new ArgumentOutOfRangeException(nameof(bitsPerSample), "bitsPerSample must be a positive multiple of 8.");

        var byteRate = sampleRate * channels * bitsPerSample / 8;
        var blockAlign = channels * bitsPerSample / 8;
        var dataSize = pcm.Length;

        var header = new byte[44];
        // RIFF chunk
        Encoding.ASCII.GetBytes("RIFF").CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), (uint)(36 + dataSize));
        Encoding.ASCII.GetBytes("WAVE").CopyTo(header, 8);
        // fmt sub-chunk
        Encoding.ASCII.GetBytes("fmt ").CopyTo(header, 12);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16, 4), 16u);     // PCM subchunk size
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(20, 2), 1);        // format = PCM
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(22, 2), (ushort)channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24, 4), (uint)sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28, 4), (uint)byteRate);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(32, 2), (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(34, 2), (ushort)bitsPerSample);
        // data sub-chunk
        Encoding.ASCII.GetBytes("data").CopyTo(header, 36);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40, 4), (uint)dataSize);

        await destination.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        if (dataSize > 0)
        {
            await destination.WriteAsync(pcm, cancellationToken).ConfigureAwait(false);
        }
    }
}
