// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Buffers;
using System.Runtime.CompilerServices;

namespace Foundry.Core.Daemon.Ipc;

/// <summary>
/// Pure newline-delimited JSON read/write framing on top of a
/// <see cref="Stream"/>. One <c>'\n'</c>-terminated JSON object per
/// frame; no length prefix, no binary framing in v1.
/// </summary>
/// <remarks>
/// <para>
/// Read path: yields <see cref="ReadOnlyMemory{T}"/> spans of UTF-8 payload
/// bytes (excluding the terminating newline). The stream is read into a
/// pooled buffer that grows as needed; partial frames are buffered until the
/// next newline arrives.
/// </para>
/// <para>
/// Write path: validates that <paramref name="jsonPayload"/> contains no
/// embedded newlines (defensive — <c>System.Text.Json</c> won't emit them in
/// non-pretty mode, but third-party producers and direct byte writes might),
/// writes the bytes, then writes a single <c>'\n'</c>.
/// </para>
/// <para>
/// Both methods are pure stream → stream — no <see cref="IpcMessage"/>
/// awareness. Callers (typically <see cref="IpcConnection"/>) handle the
/// JSON serialize/deserialize step.
/// </para>
/// </remarks>
public static class NdjsonFramer
{
    /// <summary>UTF-8 line-feed used as the frame separator.</summary>
    public const byte FrameDelimiter = (byte)'\n';

    /// <summary>
    /// Initial pooled-buffer size (4 KiB). Grown on demand for large frames;
    /// most messages are well under 1 KiB so this captures the common case
    /// without over-allocating.
    /// </summary>
    private const int InitialBufferSize = 4096;
    private static readonly byte[] DelimiterBytes = [FrameDelimiter];

    /// <summary>
    /// Reads NDJSON frames from <paramref name="source"/> until EOF or
    /// cancellation. Each yielded <see cref="ReadOnlyMemory{T}"/> is valid
    /// only until the next iteration of the enumerator — copy if you need to
    /// retain it past one MoveNextAsync.
    /// </summary>
    public static async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFramesAsync(
        Stream source,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        var pool = ArrayPool<byte>.Shared;
        var buffer = pool.Rent(InitialBufferSize);
        var dataStart = 0; // first valid byte
        var dataEnd = 0;   // one past last valid byte
        var scanStart = 0;

        try
        {
            while (true)
            {
                // Try to find a delimiter in already-buffered bytes.
                var newlineIndex = buffer.AsSpan(scanStart, dataEnd - scanStart).IndexOf(FrameDelimiter);
                if (newlineIndex >= 0)
                {
                    var frameLength = scanStart + newlineIndex - dataStart;
                    yield return new ReadOnlyMemory<byte>(buffer, dataStart, frameLength);

                    dataStart += frameLength + 1; // skip frame + delimiter
                    if (dataStart >= dataEnd)
                    {
                        // Buffer fully consumed — reset for cheaper reads.
                        dataStart = 0;
                        dataEnd = 0;
                    }
                    scanStart = dataStart;
                    continue;
                }

                scanStart = dataEnd;
                // No newline yet — compact and try to read more.
                if (dataStart > 0)
                {
                    Buffer.BlockCopy(buffer, dataStart, buffer, 0, dataEnd - dataStart);
                    dataEnd -= dataStart;
                    scanStart -= dataStart;
                    dataStart = 0;
                }

                if (dataEnd == buffer.Length)
                {
                    // Need more capacity for an oversized frame.
                    var grown = pool.Rent(buffer.Length * 2);
                    Buffer.BlockCopy(buffer, 0, grown, 0, dataEnd);
                    pool.Return(buffer);
                    buffer = grown;
                }

                var bytesRead = await source.ReadAsync(buffer.AsMemory(dataEnd), cancellationToken)
                    .ConfigureAwait(false);

                if (bytesRead == 0)
                {
                    // EOF. If we still have buffered bytes without a trailing
                    // newline, that's a truncated frame — yield it so the
                    // caller can decide. We choose lenient behaviour: a trailing
                    // unterminated frame at EOF is delivered, then the stream
                    // ends. (NDJSON "no trailing newline" is common.)
                    if (dataEnd > dataStart)
                    {
                        yield return new ReadOnlyMemory<byte>(buffer, dataStart, dataEnd - dataStart);
                    }
                    yield break;
                }

                dataEnd += bytesRead;
            }
        }
        finally
        {
            pool.Return(buffer);
        }
    }

    /// <summary>
    /// Writes <paramref name="jsonPayload"/> as a single NDJSON frame
    /// (payload + <c>\n</c>). Throws <see cref="ArgumentException"/> if the
    /// payload contains an embedded newline (<c>0x0A</c>).
    /// </summary>
    /// <remarks>
    /// We do NOT call <see cref="Stream.FlushAsync(CancellationToken)"/> here —
    /// flushing is the connection wrapper's job; for many transports (named
    /// pipes / sockets) the OS already pushes data eagerly and an explicit
    /// flush per frame would add latency.
    /// </remarks>
    public static async Task WriteFrameAsync(
        Stream destination,
        ReadOnlyMemory<byte> jsonPayload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);

        if (jsonPayload.Span.IndexOf(FrameDelimiter) >= 0)
        {
            throw new ArgumentException(
                "NDJSON payload contains an embedded newline byte (0x0A); each frame must be a single line.",
                nameof(jsonPayload));
        }

        // Large image requests should not need another payload-sized buffer.
        if (jsonPayload.Length >= InitialBufferSize)
        {
            await destination.WriteAsync(jsonPayload, cancellationToken).ConfigureAwait(false);
            await destination.WriteAsync(DelimiterBytes, cancellationToken).ConfigureAwait(false);
            return;
        }

        var length = jsonPayload.Length + 1;
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            jsonPayload.CopyTo(buffer);
            buffer[jsonPayload.Length] = FrameDelimiter;
            await destination.WriteAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
