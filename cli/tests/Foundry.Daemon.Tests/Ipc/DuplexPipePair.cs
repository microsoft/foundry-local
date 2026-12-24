// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.IO.Pipelines;

namespace Foundry.Daemon.Tests.Ipc;

/// <summary>In-memory duplex transport pair (mirrors the helper in
/// Foundry.DaemonClient.Tests so each test project stays self-contained).</summary>
internal static class DuplexPipePair
{
    public static (Stream client, Stream server) Create()
    {
        var pipeAB = new Pipe();
        var pipeBA = new Pipe();

        var client = new SplitDuplexStream(pipeBA.Reader.AsStream(), pipeAB.Writer.AsStream());
        var server = new SplitDuplexStream(pipeAB.Reader.AsStream(), pipeBA.Writer.AsStream());
        return (client, server);
    }
}

internal sealed class SplitDuplexStream : Stream
{
    private readonly Stream _read;
    private readonly Stream _write;
    public SplitDuplexStream(Stream read, Stream write) { _read = read; _write = write; }
    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => _read.Read(buffer, offset, count);
    public override int Read(Span<byte> buffer) => _read.Read(buffer);
    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _read.ReadAsync(buffer, offset, count, cancellationToken);
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => _read.ReadAsync(buffer, cancellationToken);
    public override void Write(byte[] buffer, int offset, int count) => _write.Write(buffer, offset, count);
    public override void Write(ReadOnlySpan<byte> buffer) => _write.Write(buffer);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => _write.WriteAsync(buffer, offset, count, cancellationToken);
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) => _write.WriteAsync(buffer, cancellationToken);
    public override void Flush() => _write.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => _write.FlushAsync(cancellationToken);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { _write.Dispose(); } catch { }
            try { _read.Dispose(); } catch { }
        }
        base.Dispose(disposing);
    }
}
