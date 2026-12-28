// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Buffers.Binary;
using System.Text;
using Foundry.Cli.Commands.Transcribe;

namespace Foundry.Cli.Tests.Commands.Transcribe;

[Trait("Category", "Unit")]
public class WavWriterTests
{
    [Fact]
    public async Task Header_HasCorrectMagicAndChunkIds()
    {
        var ms = new MemoryStream();
        await WavWriter.WriteAsync(ms, ReadOnlyMemory<byte>.Empty, sampleRate: 16000, channels: 1, bitsPerSample: 16);

        var bytes = ms.ToArray();
        Assert.True(bytes.Length >= 44);
        Assert.Equal("RIFF", Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal("WAVE", Encoding.ASCII.GetString(bytes, 8, 4));
        Assert.Equal("fmt ", Encoding.ASCII.GetString(bytes, 12, 4));
        Assert.Equal("data", Encoding.ASCII.GetString(bytes, 36, 4));
    }

    [Fact]
    public async Task Header_ComputesByteRateAndBlockAlign()
    {
        var ms = new MemoryStream();
        await WavWriter.WriteAsync(ms, ReadOnlyMemory<byte>.Empty, 16000, 1, 16);

        var bytes = ms.ToArray();
        var byteRate = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(28, 4));
        var blockAlign = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(32, 2));
        Assert.Equal(32000u, byteRate);
        Assert.Equal((ushort)2, blockAlign);

        var sampleRate = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24, 4));
        var channels = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(22, 2));
        var bps = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(34, 2));
        var format = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(20, 2));
        Assert.Equal(16000u, sampleRate);
        Assert.Equal((ushort)1, channels);
        Assert.Equal((ushort)16, bps);
        Assert.Equal((ushort)1, format); // PCM
    }

    [Fact]
    public async Task Header_LengthFieldsMatchPcm()
    {
        var pcm = new byte[100];
        for (var i = 0; i < pcm.Length; i++) pcm[i] = (byte)i;
        var ms = new MemoryStream();

        await WavWriter.WriteAsync(ms, pcm, 16000, 1, 16);

        var bytes = ms.ToArray();
        var dataSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40, 4));
        var riffSize = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4, 4));
        Assert.Equal(100u, dataSize);
        Assert.Equal(136u, riffSize); // 36 + 100
        Assert.Equal(144, bytes.Length); // 44 header + 100 pcm
        Assert.Equal(pcm, bytes.AsSpan(44).ToArray());
    }

    [Fact]
    public async Task RejectsInvalidArguments()
    {
        var ms = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentNullException>(async () =>
            await WavWriter.WriteAsync(null!, ReadOnlyMemory<byte>.Empty, 16000, 1, 16));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await WavWriter.WriteAsync(ms, ReadOnlyMemory<byte>.Empty, 0, 1, 16));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await WavWriter.WriteAsync(ms, ReadOnlyMemory<byte>.Empty, 16000, 0, 16));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await WavWriter.WriteAsync(ms, ReadOnlyMemory<byte>.Empty, 16000, 1, 7));
    }
}
