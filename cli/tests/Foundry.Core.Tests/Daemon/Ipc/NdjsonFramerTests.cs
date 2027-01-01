// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using Foundry.Core.Daemon.Ipc;

namespace Foundry.Core.Tests.Daemon.Ipc;

public class NdjsonFramerTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(1)]
    [InlineData(4093)]
    [InlineData(8192)]
    public async Task ReadFramesAsync_FragmentedLargeFrames_PreserveCompactionAndTrailingFrames(int chunkSize)
    {
        var expected = new[] { "first", new string('x', 100_000), "", "last" };
        using var inner = new MemoryStream(Encoding.UTF8.GetBytes(string.Join('\n', expected)));
        using var stream = new ChunkedReadStream(inner, chunkSize);
        var actual = new List<string>();
        await foreach (var frame in NdjsonFramer.ReadFramesAsync(stream))
        {
            actual.Add(Encoding.UTF8.GetString(frame.Span));
        }
        Assert.Equal(expected, actual);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(4095)]
    public async Task WriteFrameAsync_WritesPayloadAndDelimiterTogether(int length)
    {
        var payload = new string('x', length);
        using var stream = new CountingWriteStream();
        await NdjsonFramer.WriteFrameAsync(stream, Encoding.UTF8.GetBytes(payload));
        Assert.Equal(payload + "\n", Encoding.UTF8.GetString(stream.ToArray()));
        Assert.Equal(1, stream.Writes);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteFrameAsync_LargePayload_PreservesFramingWithoutCombinedBuffer()
    {
        var payload = new string('x', 100_000);
        using var stream = new CountingWriteStream();
        await NdjsonFramer.WriteFrameAsync(stream, Encoding.UTF8.GetBytes(payload));
        Assert.Equal(payload + "\n", Encoding.UTF8.GetString(stream.ToArray()));
        Assert.Equal(2, stream.Writes);
    }

    private sealed class CountingWriteStream : MemoryStream
    {
        public int Writes { get; private set; }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Writes++;
            return base.WriteAsync(buffer, cancellationToken);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadFramesAsync_YieldsEachLineSeparately()
    {
        var input = Encoding.UTF8.GetBytes("{\"a\":1}\n{\"b\":2}\n{\"c\":3}\n");
        using var stream = new MemoryStream(input);

        var frames = new List<string>();
        await foreach (var frame in NdjsonFramer.ReadFramesAsync(stream))
        {
            frames.Add(Encoding.UTF8.GetString(frame.Span));
        }

        Assert.Equal(new[] { "{\"a\":1}", "{\"b\":2}", "{\"c\":3}" }, frames);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadFramesAsync_HandlesUnterminatedTrailingFrame()
    {
        var input = Encoding.UTF8.GetBytes("{\"a\":1}\n{\"b\":2}");
        using var stream = new MemoryStream(input);

        var frames = new List<string>();
        await foreach (var frame in NdjsonFramer.ReadFramesAsync(stream))
        {
            frames.Add(Encoding.UTF8.GetString(frame.Span));
        }

        Assert.Equal(new[] { "{\"a\":1}", "{\"b\":2}" }, frames);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadFramesAsync_HandlesEmptyStream()
    {
        using var stream = new MemoryStream(Array.Empty<byte>());

        var frames = new List<ReadOnlyMemory<byte>>();
        await foreach (var frame in NdjsonFramer.ReadFramesAsync(stream))
        {
            frames.Add(frame);
        }

        Assert.Empty(frames);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(1)]
    [InlineData(63)]
    [InlineData(1024)]
    [InlineData(8192)]
    [InlineData(65_536)]
    [InlineData(1_048_576)]
    public async Task ReadFramesAsync_HandlesVariedFrameSizes(int payloadSize)
    {
        var payload = new string('x', payloadSize);
        var input = Encoding.UTF8.GetBytes(payload + "\n");
        using var stream = new MemoryStream(input);

        var collected = new List<string>();
        await foreach (var frame in NdjsonFramer.ReadFramesAsync(stream))
        {
            collected.Add(Encoding.UTF8.GetString(frame.Span));
        }

        Assert.Single(collected);
        Assert.Equal(payloadSize, collected[0].Length);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadFramesAsync_HandlesUnicodePayloads()
    {
        var unicode = "{\"emoji\":\"\ud83d\ude80\",\"han\":\"\u4e2d\u6587\"}";
        var input = Encoding.UTF8.GetBytes(unicode + "\n");
        using var stream = new MemoryStream(input);

        await using var enumerator = NdjsonFramer.ReadFramesAsync(stream).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal(unicode, Encoding.UTF8.GetString(enumerator.Current.Span));
        Assert.False(await enumerator.MoveNextAsync());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadFramesAsync_TolleratesPartialReadsAcrossFrameBoundary()
    {
        var input = Encoding.UTF8.GetBytes("{\"a\":1}\n{\"b\":2}\n{\"c\":3}\n");
        using var inner = new MemoryStream(input);
        using var slow = new ChunkedReadStream(inner, chunkSize: 3);

        var frames = new List<string>();
        await foreach (var frame in NdjsonFramer.ReadFramesAsync(slow))
        {
            frames.Add(Encoding.UTF8.GetString(frame.Span));
        }

        Assert.Equal(new[] { "{\"a\":1}", "{\"b\":2}", "{\"c\":3}" }, frames);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ReadFramesAsync_HonorsCancellation()
    {
        await using var stream = new BlockingReadStream();
        using var cts = new CancellationTokenSource(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in NdjsonFramer.ReadFramesAsync(stream, cts.Token))
            {
            }
        });
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteFrameAsync_AppendsNewline()
    {
        using var stream = new MemoryStream();
        await NdjsonFramer.WriteFrameAsync(stream, Encoding.UTF8.GetBytes("hello"));

        var bytes = stream.ToArray();
        Assert.Equal("hello\n", Encoding.UTF8.GetString(bytes));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteFrameAsync_RejectsPayloadContainingNewline()
    {
        using var stream = new MemoryStream();
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await NdjsonFramer.WriteFrameAsync(stream, Encoding.UTF8.GetBytes("bad\nframe")));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RoundTrip_WriteThenRead_PreservesPayload()
    {
        var payloads = new[]
        {
            "1",
            "{}",
            "{\"key\":\"value\"}",
            new string('x', 4097),
            "{\"emoji\":\"\ud83d\ude80\"}",
        };

        using var stream = new MemoryStream();
        foreach (var p in payloads)
        {
            await NdjsonFramer.WriteFrameAsync(stream, Encoding.UTF8.GetBytes(p));
        }

        stream.Position = 0;

        var collected = new List<string>();
        await foreach (var frame in NdjsonFramer.ReadFramesAsync(stream))
        {
            collected.Add(Encoding.UTF8.GetString(frame.Span));
        }

        Assert.Equal(payloads, collected);
    }

    private sealed class ChunkedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly int _chunkSize;

        public ChunkedReadStream(Stream inner, int chunkSize)
        {
            _inner = inner;
            _chunkSize = chunkSize;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) =>
            _inner.Read(buffer, offset, Math.Min(count, _chunkSize));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            _inner.ReadAsync(buffer[..Math.Min(buffer.Length, _chunkSize)], cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class BlockingReadStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
