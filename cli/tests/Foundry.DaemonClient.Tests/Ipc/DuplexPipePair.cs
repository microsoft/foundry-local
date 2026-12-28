// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.IO.Pipelines;

namespace Foundry.DaemonClient.Tests.Ipc;

/// <summary>
/// In-memory duplex transport pair built from two
/// <see cref="System.IO.Pipelines.Pipe"/> objects. Replaces the need for a
/// real named-pipe / UDS pair in tests of stream-based IPC code.
/// </summary>
internal static class DuplexPipePair
{
    public static (Stream client, Stream server) Create()
    {
        // pipeAB: client writes → server reads
        // pipeBA: server writes → client reads
        var pipeAB = new Pipe();
        var pipeBA = new Pipe();

        var client = new SplitDuplexStream(
            readStream: pipeBA.Reader.AsStream(),
            writeStream: pipeAB.Writer.AsStream());

        var server = new SplitDuplexStream(
            readStream: pipeAB.Reader.AsStream(),
            writeStream: pipeBA.Writer.AsStream());

        return (client, server);
    }
}

/// <summary>
/// Stream that reads from one underlying stream and writes to another.
/// Disposing closes both halves.
/// </summary>
internal sealed class SplitDuplexStream : Stream
{
    private readonly Stream _readStream;
    private readonly Stream _writeStream;

    public SplitDuplexStream(Stream readStream, Stream writeStream)
    {
        _readStream = readStream;
        _writeStream = writeStream;
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
        => _readStream.Read(buffer, offset, count);

    public override int Read(Span<byte> buffer) => _readStream.Read(buffer);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => _readStream.ReadAsync(buffer, offset, count, cancellationToken);

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        => _readStream.ReadAsync(buffer, cancellationToken);

    public override void Write(byte[] buffer, int offset, int count)
        => _writeStream.Write(buffer, offset, count);

    public override void Write(ReadOnlySpan<byte> buffer) => _writeStream.Write(buffer);

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => _writeStream.WriteAsync(buffer, offset, count, cancellationToken);

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => _writeStream.WriteAsync(buffer, cancellationToken);

    public override void Flush() => _writeStream.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => _writeStream.FlushAsync(cancellationToken);

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _writeStream.Dispose(); } catch { }
            try { _readStream.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}
