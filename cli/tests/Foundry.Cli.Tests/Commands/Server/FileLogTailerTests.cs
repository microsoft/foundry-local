// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using Foundry.Cli.Commands.Server;

namespace Foundry.Cli.Tests.Commands.Server;

[Trait("Category", "Unit")]
public class FileLogTailerTests
{
    [Theory]
    [InlineData(1, "")]
    [InlineData(2, "")]
    [InlineData(1, "new\n")]
    [InlineData(2, "new\n")]
    public async Task ReadLastLinesAsync_RestartsWhenFileIsTruncated(int truncateOnRead, string replacement)
    {
        var path = Path.Combine(Path.GetTempPath(), $"foundry-tail-{Guid.NewGuid():N}.log");
        try
        {
            await File.WriteAllTextAsync(path, "discard\nprevious\nlast\n", new UTF8Encoding(false));
            await using var stream = new BeforeReadFileStream(path, read =>
            {
                if (read == truncateOnRead)
                {
                    using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                    writer.Write(Encoding.UTF8.GetBytes(replacement));
                }
            });

            var result = await FileLogTailer.ReadLastLinesAsync(stream, 2, CancellationToken.None);

            Assert.Equal(replacement.Length == 0 ? Array.Empty<string>() : new[] { "new" }, result.Lines);
            Assert.Equal(replacement.Length, result.EndOffset);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ReadLastLinesAsync_LimitsRetriesWhenFileKeepsShrinking()
    {
        var path = Path.Combine(Path.GetTempPath(), $"foundry-tail-{Guid.NewGuid():N}.log");
        try
        {
            await File.WriteAllTextAsync(path, "continually shrinking log", new UTF8Encoding(false));
            await using var stream = new BeforeReadFileStream(path, _ =>
            {
                using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
                writer.SetLength(writer.Length - 1);
            });

            await Assert.ThrowsAsync<EndOfStreamException>(
                () => FileLogTailer.ReadLastLinesAsync(stream, 2, CancellationToken.None));

            // Each of the three attempts performs a short read followed by an EOF read.
            Assert.Equal(6, stream.ReadCount);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ReadLastLinesAsync_PropagatesCancellationAfterTruncation()
    {
        var path = Path.Combine(Path.GetTempPath(), $"foundry-tail-{Guid.NewGuid():N}.log");
        using var cts = new CancellationTokenSource();
        try
        {
            await File.WriteAllTextAsync(path, "previous\nlast\n", new UTF8Encoding(false));
            await using var stream = new BeforeReadFileStream(path, _ =>
            {
                using var writer = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
                cts.Cancel();
            });

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => FileLogTailer.ReadLastLinesAsync(stream, 2, cts.Token));

            Assert.Equal(1, stream.ReadCount);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadLastLinesAsync_DoesNotRetryUnrelatedReadErrors(bool endOfStream)
    {
        var path = Path.Combine(Path.GetTempPath(), $"foundry-tail-{Guid.NewGuid():N}.log");
        IOException error = endOfStream ? new EndOfStreamException("Read failed.") : new IOException("Read failed.");
        try
        {
            await File.WriteAllTextAsync(path, "previous\nlast\n", new UTF8Encoding(false));
            await using var stream = new BeforeReadFileStream(path, _ => throw error);

            var actual = await Assert.ThrowsAnyAsync<IOException>(
                () => FileLogTailer.ReadLastLinesAsync(stream, 2, CancellationToken.None));

            Assert.Same(error, actual);
            Assert.Equal(1, stream.ReadCount);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private sealed class BeforeReadFileStream(string path, Action<int> beforeRead)
        : FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1, useAsync: true)
    {
        public int ReadCount { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            beforeRead(++ReadCount);
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    [Theory]
    [InlineData("", 5, new string[0])]
    [InlineData("a\nb\n", 1, new[] { "b" })]
    [InlineData("a\r\nb\r\n", 2, new[] { "a", "b" })]
    [InlineData("a\n\n", 1, new[] { "" })]
    [InlineData("\n", 3, new[] { "" })]
    [InlineData("a\nb", 5, new[] { "a", "b" })]
    [InlineData("a\nb", 1, new[] { "b" })]
    public async Task ReadLastLinesAsync_PreservesLineBoundaries(string text, int count, string[] expected)
    {
        var path = Path.Combine(Path.GetTempPath(), $"foundry-tail-{Guid.NewGuid():N}.log");
        try
        {
            await File.WriteAllTextAsync(path, text, new UTF8Encoding(false));
            var result = await new FileLogTailer().ReadLastLinesAsync(path, count, CancellationToken.None);
            Assert.Equal(expected, result.Lines);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ReadLastLinesAsync_PreservesLongUnicodeLinesAcrossBlocks()
    {
        var path = Path.Combine(Path.GetTempPath(), $"foundry-tail-{Guid.NewGuid():N}.log");
        var longLine = new string('\u4e2d', 30_001);
        try
        {
            await File.WriteAllTextAsync(path, $"discard\n{longLine}\r\nlast\n", new UTF8Encoding(false));
            var result = await new FileLogTailer().ReadLastLinesAsync(path, 2, CancellationToken.None);
            Assert.Equal(new[] { longLine, "last" }, result.Lines);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task FollowAsync_LargeAppend_IsDeliveredInBoundedChunks()
    {
        // Regression: FollowAsync used to allocate `new byte[info.Length - lastLength]`
        // in one shot, which could allocate hundreds of MB if an SDK log
        // dumped a giant stack trace. The chunked version yields multiple
        // smaller strings whose total length matches the appended bytes.
        var path = Path.Combine(Path.GetTempPath(), "foundry-tailer-test-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            await File.WriteAllTextAsync(path, string.Empty);

            var tailer = new FileLogTailer(TimeSpan.FromMilliseconds(10));
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using var reader = tailer.FollowAsync(path, 0, null, cts.Token).GetAsyncEnumerator();

            var next = reader.MoveNextAsync().AsTask();
            var payload = new string('x', 200_000);
            var collected = new StringBuilder();
            var chunkCount = 0;
            try
            {
                await File.AppendAllTextAsync(path, payload);
                while (await next)
                {
                    Assert.InRange(Encoding.UTF8.GetByteCount(reader.Current), 1, 64 * 1024);
                    collected.Append(reader.Current);
                    chunkCount++;
                    if (collected.Length >= payload.Length)
                    {
                        break;
                    }
                    next = reader.MoveNextAsync().AsTask();
                }
            }
            finally
            {
                await cts.CancelAsync();
                await next;
            }

            Assert.Equal(payload, collected.ToString());
            Assert.True(chunkCount >= 4, $"Expected at least four chunks for a large append, got {chunkCount}");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ReadLastLinesAsync_ReturnsTrailingLines()
    {
        var path = Path.Combine(Path.GetTempPath(), "foundry-tailer-test-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            await File.WriteAllLinesAsync(path, new[] { "a", "b", "c", "d", "e" });
            var tailer = new FileLogTailer();

            var lines = await tailer.ReadLastLinesAsync(path, lines: 2, CancellationToken.None);

            Assert.Equal(new[] { "d", "e" }, lines.Lines);
        }
        finally
        {
            try { File.Delete(path); } catch { /* best effort */ }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FollowAsync_RetriesSuccessorLookupAfterDirectoryError(bool accessDenied)
    {
        var directory = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"follow-{Guid.NewGuid():N}"));
        try
        {
            var current = Path.Combine(directory.FullName, "current.log");
            var rotated = Path.Combine(directory.FullName, "rotated.log");
            await File.WriteAllTextAsync(current, "old\nappended\n");
            await File.WriteAllTextAsync(rotated, "new log\n");
            var failed = false;
            string? FindSuccessor(string path)
            {
                if (!failed)
                {
                    failed = true;
                    throw accessDenied
                        ? new UnauthorizedAccessException("Directory temporarily inaccessible.")
                        : new IOException("Directory temporarily unavailable.");
                }
                return path == current ? rotated : null;
            }

            var tailer = new FileLogTailer(TimeSpan.FromMilliseconds(10));
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await using var reader = tailer.FollowAsync(current, "old\n".Length, FindSuccessor, cts.Token).GetAsyncEnumerator();

            Assert.True(await reader.MoveNextAsync());
            Assert.Equal("appended\n", reader.Current);
            Assert.True(await reader.MoveNextAsync());
            Assert.Equal("new log\n", reader.Current);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FollowAsync_DrainsOldLogAfterTransientFailureBeforeSwitching(bool failOpen)
    {
        var oldBytes = System.Text.Encoding.UTF8.GetBytes("first\nlast\n");
        var openedOld = false;
        Stream Open(string path)
        {
            if (path == "rotated")
            {
                return new MemoryStream(System.Text.Encoding.UTF8.GetBytes("rotated\n"));
            }
            if (openedOld)
            {
                return new MemoryStream(oldBytes);
            }
            openedOld = true;
            return failOpen
                ? throw new IOException("Temporary open failure.")
                : new PartialReadThenFailStream(oldBytes);
        }

        var tailer = new FileLogTailer(TimeSpan.Zero, Open);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await using var reader = tailer.FollowAsync("current", 0, path => path == "current" ? "rotated" : null,
            cts.Token).GetAsyncEnumerator();

        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(failOpen ? "first\nlast\n" : "first\n", reader.Current);
        if (!failOpen)
        {
            Assert.True(await reader.MoveNextAsync());
            Assert.Equal("last\n", reader.Current);
        }
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal("rotated\n", reader.Current);
    }

    private sealed class PartialReadThenFailStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => Position == 0
                ? base.ReadAsync(buffer[.."first\n".Length], cancellationToken)
                : ValueTask.FromException<int>(new IOException("Temporary read failure."));
    }
}
