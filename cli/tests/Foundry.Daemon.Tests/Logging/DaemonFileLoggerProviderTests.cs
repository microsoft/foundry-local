// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Daemon.Logging;
using Microsoft.Extensions.Logging;
using MEL = Microsoft.Extensions.Logging;

namespace Foundry.Daemon.Tests.Logging;

/// <summary>
/// File sink behaviour: write, level filtering, daily rotation,
/// retention pruning. Tests pin the test directory under
/// <c>artifacts/tests/daemon-logs/</c> so they don't pollute <c>~/.foundry/</c>.
/// </summary>
public class DaemonFileLoggerProviderTests : IDisposable
{
    private readonly string _root;

    public DaemonFileLoggerProviderTests()
    {
        _root = Path.Combine(
            Path.GetDirectoryName(typeof(DaemonFileLoggerProviderTests).Assembly.Location)!,
            "test-logs",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best-effort */ }
    }

    /// <summary>
    /// File.ReadAllText opens with FileShare.Read which conflicts with the
    /// provider's open-for-write handle. Use a permissive share mode so we
    /// can read while the provider still owns the file (mirrors what e.g.
    /// `tail -f` does).
    /// </summary>
    private static string ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var sr = new StreamReader(fs);
        return sr.ReadToEnd();
    }

    private sealed class FrozenClock : IFileSystemClock
    {
        public DateTimeOffset UtcNow { get; set; }
    }

    private sealed class FailingFlushStream : MemoryStream
    {
        public bool FailFlush { get; set; }

        public override void Flush()
        {
            if (FailFlush) throw new IOException("Disk full");
            base.Flush();
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Write_CreatesFile_WithDateStampedName()
    {
        var clock = new FrozenClock { UtcNow = new DateTimeOffset(2025, 1, 15, 10, 0, 0, TimeSpan.Zero) };
        using var provider = new DaemonFileLoggerProvider(_root, clock, MEL.LogLevel.Information);
        var logger = provider.CreateLogger("Foundry.Daemon.Test");

        logger.LogInformation("hello world");

        var expected = Path.Combine(_root, "foundrylocald-2025-01-15.log");
        Assert.True(File.Exists(expected), $"Expected {expected} to exist.");
        var content = ReadShared(expected);
        Assert.Contains("hello world", content);
        Assert.Contains("[INF]", content);
        Assert.Contains("Foundry.Daemon.Test:", content);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Write_BelowMinLevel_IsSuppressed()
    {
        var clock = new FrozenClock { UtcNow = DateTimeOffset.UtcNow };
        using var provider = new DaemonFileLoggerProvider(_root, clock, MEL.LogLevel.Warning);
        var logger = provider.CreateLogger("test");

        logger.LogDebug("debug msg");
        logger.LogInformation("info msg");
        logger.LogWarning("warn msg");

        var content = ReadShared(provider.CurrentFilePath!);
        Assert.DoesNotContain("debug msg", content);
        Assert.DoesNotContain("info msg", content);
        Assert.Contains("warn msg", content);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Write_LogsExceptionAfterMessage()
    {
        var clock = new FrozenClock { UtcNow = new DateTimeOffset(2025, 1, 15, 10, 0, 0, TimeSpan.Zero) };
        using var provider = new DaemonFileLoggerProvider(_root, clock, MEL.LogLevel.Information);
        var logger = provider.CreateLogger("test");
        var ex = new InvalidOperationException("boom");

        logger.LogError(ex, "operation failed");

        var content = ReadShared(provider.CurrentFilePath!);
        Assert.Contains("operation failed", content);
        Assert.Contains("InvalidOperationException", content);
        Assert.Contains("boom", content);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Rotation_OnDayChange_OpensNewFile()
    {
        var clock = new FrozenClock { UtcNow = new DateTimeOffset(2025, 1, 15, 23, 59, 0, TimeSpan.Zero) };
        using var provider = new DaemonFileLoggerProvider(_root, clock, MEL.LogLevel.Information);
        var logger = provider.CreateLogger("test");

        logger.LogInformation("before midnight");
        clock.UtcNow = new DateTimeOffset(2025, 1, 16, 0, 0, 1, TimeSpan.Zero);
        logger.LogInformation("after midnight");

        var first = Path.Combine(_root, "foundrylocald-2025-01-15.log");
        var second = Path.Combine(_root, "foundrylocald-2025-01-16.log");
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));
        Assert.Contains("before midnight", ReadShared(first));
        Assert.Contains("after midnight", ReadShared(second));
        Assert.DoesNotContain("after midnight", ReadShared(first));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Write_WhenLogDirectoryCannotBeCreated_RecoversWhenPathBecomesAvailable()
    {
        var clock = new FrozenClock { UtcNow = new DateTimeOffset(2025, 1, 15, 0, 0, 0, TimeSpan.Zero) };
        var logs = Path.Combine(_root, "logs");
        File.WriteAllText(logs, "blocks directory creation");

        using var provider = new DaemonFileLoggerProvider(logs, clock, MEL.LogLevel.Information);
        var logger = provider.CreateLogger("test");
        logger.LogInformation("cannot be written");

        File.Delete(logs);
        logger.LogInformation("logging recovered");

        Assert.Contains("logging recovered", ReadShared(Path.Combine(logs, "foundrylocald-2025-01-15.log")));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Rotation_RecreatesRemovedLogDirectory()
    {
        var clock = new FrozenClock { UtcNow = new DateTimeOffset(2025, 1, 15, 23, 59, 0, TimeSpan.Zero) };
        var logs = Path.Combine(_root, "logs");
        using var provider = new DaemonFileLoggerProvider(logs, clock, MEL.LogLevel.Information);
        var logger = provider.CreateLogger("test");
        logger.LogInformation("before midnight");

        File.Move(Path.Combine(logs, "foundrylocald-2025-01-15.log"), Path.Combine(_root, "archived.log"));
        Directory.Delete(logs);
        clock.UtcNow = clock.UtcNow.AddMinutes(2);
        logger.LogInformation("after midnight");

        Assert.Contains("after midnight", ReadShared(Path.Combine(logs, "foundrylocald-2025-01-16.log")));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void PruneOnRotation_DeletesFilesOlderThanRetention()
    {
        // Seed 10 days of empty log files dated relative to the "now" we'll
        // use for the first write below.
        var now = new DateTimeOffset(2025, 1, 15, 0, 0, 0, TimeSpan.Zero);
        for (int i = 1; i <= 10; i++)
        {
            var stale = now.AddDays(-i);
            var path = Path.Combine(_root, $"foundrylocald-{stale:yyyy-MM-dd}.log");
            File.WriteAllText(path, $"day -{i}\n");
        }

        var clock = new FrozenClock { UtcNow = now };
        using var provider = new DaemonFileLoggerProvider(_root, clock, MEL.LogLevel.Information, TimeSpan.FromDays(7));
        var logger = provider.CreateLogger("test");

        // First write triggers EnsureWriterFor → PruneOlderThanRetention.
        logger.LogInformation("today");

        // Cutoff = now - 7d = 2025-01-08. Files strictly older than that
        // (i.e. 01-07 and earlier) must be pruned. 01-08 .. 01-14 must remain.
        Assert.False(File.Exists(Path.Combine(_root, "foundrylocald-2025-01-05.log")));
        Assert.False(File.Exists(Path.Combine(_root, "foundrylocald-2025-01-07.log")));
        Assert.True(File.Exists(Path.Combine(_root, "foundrylocald-2025-01-08.log")));
        Assert.True(File.Exists(Path.Combine(_root, "foundrylocald-2025-01-14.log")));
        Assert.True(File.Exists(Path.Combine(_root, "foundrylocald-2025-01-15.log")));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void PruneOnRotation_IgnoresUnrecognisedFiles()
    {
        var notOurs = Path.Combine(_root, "garbage.txt");
        File.WriteAllText(notOurs, "untouched");

        var clock = new FrozenClock { UtcNow = new DateTimeOffset(2025, 1, 15, 0, 0, 0, TimeSpan.Zero) };
        using var provider = new DaemonFileLoggerProvider(_root, clock, MEL.LogLevel.Information);
        var logger = provider.CreateLogger("test");

        logger.LogInformation("today");

        Assert.True(File.Exists(notOurs));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void PruneOnRotation_EnumerationFailureKeepsTheWriterUsable()
    {
        var clock = new FrozenClock { UtcNow = new DateTimeOffset(2025, 1, 15, 0, 0, 0, TimeSpan.Zero) };
        var stale = Path.Combine(_root, "foundrylocald-2025-01-01.log");
        File.WriteAllText(stale, "old log");
        var pruneAttempts = 0;
        IEnumerable<string> EnumerateThenFail()
        {
            pruneAttempts++;
            yield return stale;
            throw new IOException("Log directory enumeration failed");
        }

        using var provider = new DaemonFileLoggerProvider(_root, clock, MEL.LogLevel.Information)
        {
            EnumerateLogFiles = (_, _) => EnumerateThenFail(),
        };
        var logger = provider.CreateLogger("test");
        logger.LogInformation("first line");
        logger.LogInformation("second line");

        Assert.Equal(1, pruneAttempts);
        Assert.False(File.Exists(stale));
        var content = ReadShared(Path.Combine(_root, "foundrylocald-2025-01-15.log"));
        Assert.Contains("first line", content);
        Assert.Contains("second line", content);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Flush_DoesNotThrow_BeforeFirstWrite()
    {
        var clock = new FrozenClock { UtcNow = DateTimeOffset.UtcNow };
        using var provider = new DaemonFileLoggerProvider(_root, clock, MEL.LogLevel.Information);

        provider.Flush();      // no writer yet — must be a no-op
        Assert.Null(provider.CurrentFilePath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Unit")]
    public void FlushFailure_ReleasesStreamAndNextWriteRecovers(bool explicitFlush)
    {
        var clock = new FrozenClock { UtcNow = DateTimeOffset.UtcNow };
        using var failingStream = new FailingFlushStream();
        Stream? nextStream = failingStream;
        using var provider = new DaemonFileLoggerProvider(_root, clock, MEL.LogLevel.Information,
            openStream: path =>
            {
                var stream = nextStream;
                nextStream = null;
                return stream ?? File.OpenWrite(path);
            });
        var logger = provider.CreateLogger("test");
        logger.LogInformation("before failure");

        failingStream.FailFlush = true;
        if (explicitFlush) provider.Flush();
        else logger.LogInformation("lost on flush");

        Assert.False(failingStream.CanWrite);
        Assert.Null(provider.CurrentFilePath);

        logger.LogInformation("recovered");
        var path = provider.CurrentFilePath!;
        provider.Dispose();

        Assert.Contains("recovered", File.ReadAllText(path));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Dispose_FinalFlushFailureStillClosesTheStream()
    {
        var clock = new FrozenClock { UtcNow = DateTimeOffset.UtcNow };
        using var stream = new FailingFlushStream();
        using var provider = new DaemonFileLoggerProvider(_root, clock, MEL.LogLevel.Information, openStream: _ => stream);
        provider.CreateLogger("test").LogInformation("before failure");

        stream.FailFlush = true;
        provider.Dispose();

        Assert.False(stream.CanWrite);
        Assert.Null(provider.CurrentFilePath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Dispose_IsIdempotent_AndSilencesSubsequentWrites()
    {
        var clock = new FrozenClock { UtcNow = new DateTimeOffset(2025, 1, 15, 10, 0, 0, TimeSpan.Zero) };
        var provider = new DaemonFileLoggerProvider(_root, clock, MEL.LogLevel.Information);
        var logger = provider.CreateLogger("test");
        logger.LogInformation("alive");

        provider.Dispose();
        provider.Dispose();    // second call is a no-op

        // Subsequent writes are dropped silently — the logger contract must
        // not throw for late writes that race with shutdown.
        logger.LogInformation("ignored");

        var content = ReadShared(Path.Combine(_root, "foundrylocald-2025-01-15.log"));
        Assert.Contains("alive", content);
        Assert.DoesNotContain("ignored", content);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void CreateLogger_NullCategory_DoesNotThrow()
    {
        var clock = new FrozenClock { UtcNow = new DateTimeOffset(2025, 1, 15, 10, 0, 0, TimeSpan.Zero) };
        using var provider = new DaemonFileLoggerProvider(_root, clock, MEL.LogLevel.Information);

        var logger = provider.CreateLogger(null!);
        logger.LogInformation("anon");

        var content = ReadShared(provider.CurrentFilePath!);
        Assert.Contains("anon", content);
    }

    [Theory]
    [InlineData("foundrylocald-2025-01-15.log", true)]
    [InlineData("foundrylocald-2025-13-01.log", false)]
    [InlineData("foundrylocald-bogus.log", false)]
    [InlineData("daemon-2025-01-15.log", false)]
    [InlineData("foundrylocald-2025-01-15.txt", false)]
    [Trait("Category", "Unit")]
    public void TryParseDate_RecognisesOnlyOurNamingScheme(string fileName, bool expected)
    {
        var actual = DaemonFileLoggerProvider.TryParseDate(fileName, out _);
        Assert.Equal(expected, actual);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Constructor_NullArgs_Throw()
    {
        var clock = new FrozenClock();
        Assert.Throws<ArgumentException>(() => new DaemonFileLoggerProvider("", clock, MEL.LogLevel.Information));
        Assert.Throws<ArgumentException>(() => new DaemonFileLoggerProvider("   ", clock, MEL.LogLevel.Information));
        Assert.Throws<ArgumentNullException>(() => new DaemonFileLoggerProvider(_root, null!, MEL.LogLevel.Information));
    }
}
