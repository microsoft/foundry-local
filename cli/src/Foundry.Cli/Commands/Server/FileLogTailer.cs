// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Text;

namespace Foundry.Cli.Commands.Server;

/// <summary>
/// Production <see cref="ILogTailer"/>. Reads the file with
/// <see cref="FileShare.ReadWrite"/> | <see cref="FileShare.Delete"/> so the
/// daemon's daily-rotated writer can keep appending and rolling without
/// blocking the reader.
/// </summary>
internal sealed class FileLogTailer : ILogTailer
{
    private readonly TimeSpan _pollInterval;
    private readonly Func<string, Stream> _openForFollow;

    public FileLogTailer(TimeSpan? pollInterval = null, Func<string, Stream>? openForFollow = null)
    {
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(250);
        _openForFollow = openForFollow ?? OpenForFollow;
    }

    public async Task<LogSnapshot> ReadLastLinesAsync(
        string path,
        int lines,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (lines <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(lines), lines, "Must be greater than zero.");
        }

        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: FollowChunkSize, useAsync: true);
        return await ReadLastLinesAsync(stream, lines, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<LogSnapshot> ReadLastLinesAsync(
        FileStream stream,
        int lines,
        CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var end = stream.Length;
            try
            {
                var snapshot = await ReadSnapshotAsync(stream, end, lines, cancellationToken).ConfigureAwait(false);
                return new LogSnapshot(snapshot, end);
            }
            catch (EndOfStreamException) when (attempt < 2 && stream.Length < end)
            {
                // A concurrent clear invalidated the snapshot; retry from the new length.
            }
        }
    }

    private static async Task<IReadOnlyList<string>> ReadSnapshotAsync(
        FileStream stream,
        long end,
        int lines,
        CancellationToken cancellationToken)
    {
        if (end == 0)
        {
            return Array.Empty<string>();
        }

        var buffer = new byte[FollowChunkSize];
        var position = end;
        var startOffset = 0L;
        var remainingLines = lines;
        while (position > 0 && remainingLines > 0)
        {
            var count = (int)Math.Min(position, buffer.Length);
            position -= count;
            stream.Seek(position, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
            for (var i = count - 1; i >= 0; i--)
            {
                if (buffer[i] != (byte)'\n' || position + i == end - 1)
                {
                    continue;
                }
                if (--remainingLines == 0)
                {
                    startOffset = position + i + 1;
                    break;
                }
            }
        }

        stream.Seek(startOffset, SeekOrigin.Begin);
        var bytes = new byte[checked((int)(end - startOffset))];
        await stream.ReadExactlyAsync(bytes, cancellationToken).ConfigureAwait(false);
        var text = Encoding.UTF8.GetString(bytes);
        var all = text.Split('\n');

        // Trim trailing empty entry from a final newline so it doesn't show
        // as a phantom blank line in the output.
        var effectiveLength = all.Length > 0 && all[^1].Length == 0 ? all.Length - 1 : all.Length;

        var start = Math.Max(0, effectiveLength - lines);
        var result = new List<string>(effectiveLength - start);
        for (var i = start; i < effectiveLength; i++)
        {
            // Strip a trailing CR from CRLF-on-disk so consumers don't
            // double-render newlines.
            var line = all[i];
            if (line.EndsWith('\r'))
            {
                line = line[..^1];
            }
            result.Add(line);
        }
        return result;
    }

    /// <summary>
    /// Maximum bytes read in a single FollowAsync poll iteration. Bounds the
    /// per-yield allocation so a sudden burst (e.g. an SDK log dump after a
    /// model load or a stack trace dump) doesn't allocate a multi-MB buffer
    /// in one shot. Larger appends are split across multiple yields.
    /// </summary>
    private const int FollowChunkSize = 64 * 1024;

    public async IAsyncEnumerable<string> FollowAsync(
        string path,
        long offset,
        Func<string, string?>? findSuccessor,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);

        var buffer = new byte[FollowChunkSize];

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_pollInterval, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }

            // Check for rotation before reading the old file so its final writes are drained.
            var successor = TryFindSuccessor(findSuccessor, path);
            bool drained;
            using (var stream = TryOpenForFollow(path, out drained))
            {
                if (stream is not null && TryPrepareForFollow(stream, ref offset, out var end))
                {
                    while (offset < end && !cancellationToken.IsCancellationRequested)
                    {
                        var count = (int)Math.Min(end - offset, buffer.Length);
                        int read;
                        try
                        {
                            read = await stream.ReadAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                        }
                        catch (IOException)
                        {
                            break;
                        }

                        if (read == 0)
                        {
                            break;
                        }

                        offset += read;
                        yield return Encoding.UTF8.GetString(buffer, 0, read);
                    }
                    drained = offset >= end;
                }
            }

            if (successor is not null && drained)
            {
                path = successor;
                offset = 0;
            }
        }
    }

    private static string? TryFindSuccessor(Func<string, string?>? findSuccessor, string path)
    {
        try
        {
            return findSuccessor?.Invoke(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep tailing the current file and retry discovery on the next poll.
            return null;
        }
    }

    private static Stream OpenForFollow(string path) =>
        new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: FollowChunkSize, useAsync: true);

    private Stream? TryOpenForFollow(string path, out bool missing)
    {
        missing = false;
        try
        {
            return _openForFollow(path);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            missing = true;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool TryPrepareForFollow(Stream stream, ref long offset, out long end)
    {
        try
        {
            end = stream.Length;
            var start = end < offset ? 0 : offset;
            stream.Seek(start, SeekOrigin.Begin);
            offset = start;
            return true;
        }
        catch (IOException)
        {
            end = 0;
            return false;
        }
    }
}
