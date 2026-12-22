// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using Foundry.Daemon.Sdk.Sse;

namespace Foundry.Daemon.Tests.Sdk.Sse;

[Trait("Category", "Unit")]
public sealed class SseEventReaderTests
{
    [Fact]
    public async Task Parses_Single_Event_With_Event_And_Data()
    {
        var events = await ReadAllAsync("event: ping\ndata: hello\n\n");

        var evt = Assert.Single(events);
        Assert.Equal("ping", evt.EventType);
        Assert.Equal("hello", evt.Data);
    }

    [Fact]
    public async Task Multiline_Data_Concatenates_With_Linefeed()
    {
        var events = await ReadAllAsync("event: ping\ndata: line one\ndata: line two\n\n");

        var evt = Assert.Single(events);
        Assert.Equal("line one\nline two", evt.Data);
    }

    [Fact]
    public async Task Comment_Lines_Skipped()
    {
        var events = await ReadAllAsync(": keep-alive comment\nevent: ping\n: another\ndata: hi\n\n");

        var evt = Assert.Single(events);
        Assert.Equal("ping", evt.EventType);
        Assert.Equal("hi", evt.Data);
    }

    [Fact]
    public async Task Empty_Stream_Yields_Nothing()
    {
        var events = await ReadAllAsync(string.Empty);

        Assert.Empty(events);
    }

    [Fact]
    public async Task Blank_Lines_Without_Fields_Are_Skipped()
    {
        var events = await ReadAllAsync("\n\n\nevent: ping\ndata: hi\n\n");

        var evt = Assert.Single(events);
        Assert.Equal("ping", evt.EventType);
        Assert.Equal("hi", evt.Data);
    }

    [Fact]
    public async Task Crlf_Line_Endings_Work()
    {
        var events = await ReadAllAsync("event: ping\r\ndata: hi\r\n\r\n");

        var evt = Assert.Single(events);
        Assert.Equal("ping", evt.EventType);
        Assert.Equal("hi", evt.Data);
    }

    [Fact]
    public async Task Multiple_Events_Streamed()
    {
        var events = await ReadAllAsync(
            "event: a\ndata: one\n\nevent: b\ndata: two\n\nevent: c\ndata: three\n\n");

        Assert.Collection(events,
            e => Assert.Equal(("a", "one"), (e.EventType, e.Data)),
            e => Assert.Equal(("b", "two"), (e.EventType, e.Data)),
            e => Assert.Equal(("c", "three"), (e.EventType, e.Data)));
    }

    [Fact]
    public async Task Event_Without_Trailing_Blank_Line_Flushed_At_Eof()
    {
        var events = await ReadAllAsync("event: ping\ndata: hi");

        var evt = Assert.Single(events);
        Assert.Equal("ping", evt.EventType);
        Assert.Equal("hi", evt.Data);
    }

    [Fact]
    public async Task Chunk_Boundary_Mid_Line_Reassembled()
    {
        var raw = "event: ping\ndata: hello-world\n\n";
        var stream = new SingleByteAtATimeStream(Encoding.UTF8.GetBytes(raw));

        var events = await ReadAllAsync(stream);

        var evt = Assert.Single(events);
        Assert.Equal("ping", evt.EventType);
        Assert.Equal("hello-world", evt.Data);
    }

    [Fact]
    public async Task Utf8_Split_Across_Reads_Not_Corrupted()
    {
        // Multi-byte UTF-8 character (é = 0xC3 0xA9) split across read boundaries.
        var raw = "event: ping\ndata: caf\u00e9\n\n";
        var stream = new SingleByteAtATimeStream(Encoding.UTF8.GetBytes(raw));

        var events = await ReadAllAsync(stream);

        var evt = Assert.Single(events);
        Assert.Equal("caf\u00e9", evt.Data);
    }

    [Fact]
    public async Task Data_Done_Sentinel_Passed_Through_Unchanged()
    {
        var events = await ReadAllAsync("data: [DONE]\n\n");

        var evt = Assert.Single(events);
        Assert.Equal(string.Empty, evt.EventType);
        Assert.Equal("[DONE]", evt.Data);
    }

    [Fact]
    public async Task Data_Only_Event_With_No_Event_Field_Yields_Empty_Type()
    {
        var events = await ReadAllAsync("data: payload\n\n");

        var evt = Assert.Single(events);
        Assert.Equal(string.Empty, evt.EventType);
        Assert.Equal("payload", evt.Data);
    }

    [Fact]
    public async Task Field_Without_Space_After_Colon_Is_Parsed()
    {
        var events = await ReadAllAsync("event:ping\ndata:hi\n\n");

        var evt = Assert.Single(events);
        Assert.Equal("ping", evt.EventType);
        Assert.Equal("hi", evt.Data);
    }

    [Fact]
    public async Task Unknown_Field_Names_Are_Ignored()
    {
        var events = await ReadAllAsync("retry: 1000\nevent: ping\nid: 7\ndata: hi\n\n");

        var evt = Assert.Single(events);
        Assert.Equal("ping", evt.EventType);
        Assert.Equal("hi", evt.Data);
    }

    [Fact]
    public async Task Pending_Read_Observes_Cancellation_Without_Synchronous_Read()
    {
        using var cts = new CancellationTokenSource();
        var stream = new AsyncOnlyPendingStream();
        var enumerator = SseEventReader.ReadAsync(stream, cts.Token).GetAsyncEnumerator(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await enumerator.MoveNextAsync());
        await enumerator.DisposeAsync();
    }

    private static Task<List<SseEvent>> ReadAllAsync(string raw)
    {
        var stream = new MemoryStream(Encoding.UTF8.GetBytes(raw));
        return ReadAllAsync(stream);
    }

    private static async Task<List<SseEvent>> ReadAllAsync(Stream stream)
    {
        var list = new List<SseEvent>();
        await foreach (var evt in SseEventReader.ReadAsync(stream, CancellationToken.None))
        {
            list.Add(evt);
        }
        return list;
    }

    /// <summary>
    /// Hands out one byte per Read* call to expose any chunk-boundary or
    /// UTF-8 reassembly bugs in the reader's buffering.
    /// </summary>
    private sealed class SingleByteAtATimeStream : Stream
    {
        private readonly byte[] _buffer;
        private int _position;

        public SingleByteAtATimeStream(byte[] buffer)
        {
            _buffer = buffer;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _buffer.Length;
        public override long Position
        {
            get => _position;
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= _buffer.Length || count == 0)
            {
                return 0;
            }
            buffer[offset] = _buffer[_position++];
            return 1;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => Task.FromResult(Read(buffer, offset, count));

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_position >= _buffer.Length || buffer.Length == 0)
            {
                return ValueTask.FromResult(0);
            }
            buffer.Span[0] = _buffer[_position++];
            return ValueTask.FromResult(1);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class AsyncOnlyPendingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new InvalidOperationException("Synchronous reads should not be used.");

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromCanceled<int>(cancellationToken);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromCanceled<int>(cancellationToken);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
