// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using Foundry.Cli.Commands.Server;
using Foundry.Core.Daemon;
using Foundry.Core.Sdk;
using NSubstitute;

namespace Foundry.Cli.Tests.Commands.Server;

[Trait("Category", "Unit")]
[Collection(nameof(ServerEnvCollection))]
public class ServerLogsCommandTests
{
    private static IServerService NewServerNoOp()
    {
        // Status is not consumed by `server logs`, but the DI registration
        // still requires *something* to satisfy IServerService.
        return Substitute.For<IServerService>();
    }

    [Fact]
    public async Task Logs_PrintsLastNLines()
    {
        using var home = new FoundryHomeScope();
        var logsDir = Path.Combine(home.Home, DaemonPaths.LogsDirectoryName);
        Directory.CreateDirectory(logsDir);
        var logPath = Path.Combine(logsDir, "foundrylocald-2025-01-01.log");
        await File.WriteAllLinesAsync(logPath, new[]
        {
            "line-1", "line-2", "line-3", "line-4", "line-5",
        });

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(
            NewServerNoOp(), new[] { "server", "logs", "--lines", "2" });

        Assert.Equal(0, exit);
        Assert.DoesNotContain("line-1", console.Output);
        Assert.DoesNotContain("line-3", console.Output);
        Assert.Contains("line-4", console.Output);
        Assert.Contains("line-5", console.Output);
    }

    [Fact]
    public async Task Logs_DefaultLineCount_ShowsAllWhenFileSmaller()
    {
        using var home = new FoundryHomeScope();
        var logsDir = Path.Combine(home.Home, DaemonPaths.LogsDirectoryName);
        Directory.CreateDirectory(logsDir);
        var logPath = Path.Combine(logsDir, "foundrylocald-2025-01-01.log");
        await File.WriteAllLinesAsync(logPath, new[] { "only-line" });

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(
            NewServerNoOp(), new[] { "server", "logs" });

        Assert.Equal(0, exit);
        Assert.Contains("only-line", console.Output);
    }

    [Fact]
    public async Task Logs_MissingFile_PrintsClearError()
    {
        using var home = new FoundryHomeScope();
        // No logs directory.

        var (exit, _, jsonWriter) = await ServerCommandTestHost.InvokeAsync(
            NewServerNoOp(), new[] { "server", "logs" });

        Assert.NotEqual(0, exit);
        Assert.Contains("No daemon logs", jsonWriter.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Logs_RendersAllThreeCategoriesWithSectionHeaders_WhenAllPresent()
    {
        using var home = new FoundryHomeScope();
        var logsDir = Path.Combine(home.Home, DaemonPaths.LogsDirectoryName);
        Directory.CreateDirectory(logsDir);

        await File.WriteAllLinesAsync(Path.Combine(logsDir, "foundrylocald-2025-01-01.log"),
            new[] { "daemon-line" });
        await File.WriteAllLinesAsync(Path.Combine(logsDir, "foundry20250101.log"),
            new[] { "sdk-managed-line" });
        await File.WriteAllLinesAsync(Path.Combine(logsDir, "foundry.core20250101.log"),
            new[] { "sdk-native-line" });

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(
            NewServerNoOp(), new[] { "server", "logs" });

        Assert.Equal(0, exit);
        Assert.Contains("daemon", console.Output);
        Assert.Contains("daemon-line", console.Output);
        Assert.Contains("sdk (managed)", console.Output);
        Assert.Contains("sdk-managed-line", console.Output);
        Assert.Contains("sdk (native)", console.Output);
        Assert.Contains("sdk-native-line", console.Output);
    }

    [Fact]
    public async Task Logs_OmitsCategory_WhenNoMatchingFile()
    {
        using var home = new FoundryHomeScope();
        var logsDir = Path.Combine(home.Home, DaemonPaths.LogsDirectoryName);
        Directory.CreateDirectory(logsDir);

        // Only the SDK-managed file exists; the daemon and SDK-native categories
        // should silently drop out.
        await File.WriteAllLinesAsync(Path.Combine(logsDir, "foundry20250101.log"),
            new[] { "sdk-managed-line" });

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(
            NewServerNoOp(), new[] { "server", "logs" });

        Assert.Equal(0, exit);
        Assert.Contains("sdk (managed)", console.Output);
        Assert.Contains("sdk-managed-line", console.Output);
        Assert.DoesNotContain("sdk (native)", console.Output);
        // "daemon" appears only as a section header — no daemon file present here.
        Assert.DoesNotContain("── daemon ──", console.Output);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Logs_UsesLatestUtcLogInConfigHome(bool hasStartupDiscovery)
    {
        using var home = new FoundryHomeScope(separateConfigHome: true);
        var logsDir = Path.Combine(home.ConfigHome, "logs");
        var legacyDir = Path.Combine(home.Home, "logs");
        Directory.CreateDirectory(logsDir);
        Directory.CreateDirectory(legacyDir);
        var startupLog = Path.Combine(logsDir, "foundrylocald-2025-01-01.log");
        await File.WriteAllTextAsync(startupLog, "startup-log\n");
        await File.WriteAllTextAsync(Path.Combine(logsDir, "foundrylocald-2025-01-02.log"), "current-log\n");
        File.SetLastWriteTimeUtc(startupLog, DateTime.UtcNow.AddMinutes(1));
        if (hasStartupDiscovery)
        {
            await WriteDiscoveryAsync(startupLog);
        }

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(NewServerNoOp(), ["server", "logs"]);

        Assert.Equal(0, exit);
        Assert.Contains("current-log", console.Output);
        Assert.DoesNotContain("startup-log", console.Output);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Logs_PreservesLegacyDaemonPrecedenceOnlyWhileLive(bool isLive, bool startupFileExists)
    {
        using var home = new FoundryHomeScope(separateConfigHome: true);
        var logsDir = Path.Combine(home.ConfigHome, "logs");
        var legacyDir = Path.Combine(home.Home, "logs");
        Directory.CreateDirectory(logsDir);
        Directory.CreateDirectory(legacyDir);
        var startupLog = Path.Combine(legacyDir, "foundrylocald-2025-01-01.log");
        var legacyLog = Path.Combine(legacyDir, "foundrylocald-2025-01-02.log");
        var configuredLog = Path.Combine(logsDir, "foundrylocald-2025-01-03.log");
        if (startupFileExists)
        {
            await File.WriteAllTextAsync(startupLog, "legacy startup\n");
        }
        await File.WriteAllTextAsync(legacyLog, "legacy rotation\n");
        await File.WriteAllTextAsync(configuredLog, "configured log\n");
        File.SetLastWriteTimeUtc(legacyLog, DateTime.UtcNow.AddMinutes(1));
        await WriteDiscoveryAsync(startupLog);

        var sources = await ServerCommandTree.ResolveLogSourcesAsync(CancellationToken.None, isLive ? _ => true : null);

        Assert.Equal(isLive ? legacyLog : configuredLog, Assert.Single(sources).Path);
    }

    [Fact]
    public async Task Logs_DisplaysDiscoveredLogWhenOptionalDirectoryIsInaccessible()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var home = new FoundryHomeScope(separateConfigHome: true);
        var unavailable = Directory.CreateDirectory(Path.Combine(home.ConfigHome, "logs")).FullName;
        var discovered = Path.Combine(home.Home, "old-daemon.log");
        await File.WriteAllTextAsync(discovered, "discovered log contents\n");
        await WriteDiscoveryAsync(discovered);
        var mode = File.GetUnixFileMode(unavailable);
        try
        {
            File.SetUnixFileMode(unavailable, UnixFileMode.None);

            var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(
                NewServerNoOp(), new[] { "server", "logs" });

            Assert.Equal(0, exit);
            Assert.Contains("discovered log contents", console.Output);
        }
        finally
        {
            File.SetUnixFileMode(unavailable, mode);
        }
    }

    [Fact]
    public async Task Logs_SelectsNewestSdkLogAcrossBothHomesWhenNoDaemonLogExists()
    {
        using var home = new FoundryHomeScope(separateConfigHome: true);
        var logsDir = Path.Combine(home.ConfigHome, "logs");
        var legacyDir = Path.Combine(home.Home, "logs");
        Directory.CreateDirectory(logsDir);
        Directory.CreateDirectory(legacyDir);
        var managed = Path.Combine(legacyDir, "foundry20250101.log");
        var native = Path.Combine(logsDir, "foundry.core20250101.log");
        await File.WriteAllTextAsync(managed, "newer managed log\n");
        await File.WriteAllTextAsync(native, "newer native log\n");
        await File.WriteAllTextAsync(Path.Combine(logsDir, "foundry20250102.log"), "older managed log\n");
        await File.WriteAllTextAsync(Path.Combine(legacyDir, "foundry.core20250102.log"), "older native log\n");
        File.SetLastWriteTimeUtc(managed, DateTime.UtcNow.AddMinutes(1));
        File.SetLastWriteTimeUtc(native, DateTime.UtcNow.AddMinutes(1));

        var sources = await ServerCommandTree.ResolveLogSourcesAsync(CancellationToken.None);

        Assert.Equal(new[] { managed, native }, sources.Select(source => source.Path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Logs_PrefersSdkLogsBesideLiveDaemonWithPerCategoryFallback(bool hasSiblingNativeLog)
    {
        using var home = new FoundryHomeScope(separateConfigHome: true);
        var logsDir = Path.Combine(home.ConfigHome, "logs");
        var legacyDir = Path.Combine(home.Home, "logs");
        Directory.CreateDirectory(logsDir);
        Directory.CreateDirectory(legacyDir);
        var daemonLog = Path.Combine(legacyDir, "foundrylocald-2025-01-01.log");
        var managed = Path.Combine(legacyDir, "foundry20250101.log");
        var native = Path.Combine(legacyDir, "foundry.core20250101.log");
        var newerManaged = Path.Combine(logsDir, "foundry20250102.log");
        var newerNative = Path.Combine(logsDir, "foundry.core20250102.log");
        await File.WriteAllTextAsync(daemonLog, "live daemon log\n");
        await File.WriteAllTextAsync(Path.Combine(logsDir, "foundrylocald-2025-01-02.log"), "other daemon log\n");
        await File.WriteAllTextAsync(managed, "live daemon managed log\n");
        if (hasSiblingNativeLog)
        {
            await File.WriteAllTextAsync(native, "live daemon native log\n");
        }
        await File.WriteAllTextAsync(newerManaged, "other managed log\n");
        await File.WriteAllTextAsync(newerNative, "other native log\n");
        File.SetLastWriteTimeUtc(newerManaged, DateTime.UtcNow.AddMinutes(1));
        File.SetLastWriteTimeUtc(newerNative, DateTime.UtcNow.AddMinutes(1));
        await WriteDiscoveryAsync(daemonLog);

        var sources = await ServerCommandTree.ResolveLogSourcesAsync(CancellationToken.None, _ => true);

        Assert.Equal(new[] { daemonLog, managed, hasSiblingNativeLog ? native : newerNative },
            sources.Select(source => source.Path));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Logs_PreservesLegacyDiscovery(bool hasDiscoveredLog)
    {
        using var home = new FoundryHomeScope(separateConfigHome: true);
        var discoveredLog = Path.Combine(home.Home, "old-daemon.log");
        var legacyDir = Path.Combine(home.Home, "logs");
        Directory.CreateDirectory(legacyDir);
        await File.WriteAllTextAsync(Path.Combine(legacyDir, "foundrylocald-2025-01-01.log"), "legacy-glob\n");
        await File.WriteAllTextAsync(Path.Combine(legacyDir, "foundry.core20250101.log"), "legacy-native\n");
        if (hasDiscoveredLog)
        {
            await File.WriteAllTextAsync(discoveredLog, "discovered-legacy-log\n");
        }
        await WriteDiscoveryAsync(discoveredLog);

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(NewServerNoOp(), ["server", "logs"]);

        Assert.Equal(0, exit);
        Assert.Contains(hasDiscoveredLog ? "discovered-legacy-log" : "legacy-glob", console.Output);
        Assert.Contains("legacy-native", console.Output);
        Assert.DoesNotContain(hasDiscoveredLog ? "legacy-glob" : "discovered-legacy-log", console.Output);
    }

    private static Task WriteDiscoveryAsync(string logFile)
        => DaemonDiscoveryFile.WriteAsync(new DaemonDiscoveryInfo(
            int.MaxValue, [], 1, "test", "test", "test", DateTimeOffset.UtcNow, logFile));

    [Fact]
    public void IsSdkManagedLogName_AcceptsDigitSuffix_RejectsDaemonAndNative()
    {
        // White-box check on the filter that distinguishes SDK-managed
        // ("foundry20250101.log") from the other two patterns. Ensures we
        // never double-count files across categories.
        Assert.True(InvokeFilter("foundry20250101.log"));
        Assert.True(InvokeFilter("foundry1.log"));
        Assert.False(InvokeFilter("foundry.core20250101.log"));
        Assert.False(InvokeFilter("foundrylocald-2025-01-01.log"));
        Assert.False(InvokeFilter("foundry.log"));
        Assert.False(InvokeFilter("foundry-extra.log"));
        // Mixed alpha+digit after prefix must be rejected (e.g. foundry1x.log
        // would be misclassified by a first-char-only check).
        Assert.False(InvokeFilter("foundry1x.log"));
        Assert.False(InvokeFilter("foundry20250101abc.log"));

        static bool InvokeFilter(string name)
        {
            // Reach the private filter via the resolver indirectly: drop a
            // single file under FOUNDRY_HOME/logs and see whether the
            // sdk-managed slot picks it up.
            using var home = new FoundryHomeScope();
            var dir = Path.Combine(home.Home, DaemonPaths.LogsDirectoryName);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, name), string.Empty);
            var sources = ServerCommandTree.ResolveLogSourcesAsync(CancellationToken.None).GetAwaiter().GetResult();
            return sources.Any(s => s.Label == "sdk (managed)");
        }
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public async Task Logs_NonPositiveLines_ReturnsExit2(string lines)
    {
        using var home = new FoundryHomeScope();

        var (exit, _, _) = await ServerCommandTestHost.InvokeAsync(
            NewServerNoOp(), new[] { "server", "logs", "--lines", lines });

        Assert.Equal(2, exit);
    }

    [Fact]
    public async Task Logs_JsonMode_IsRejectedWithExit2()
    {
        using var home = new FoundryHomeScope();

        var (exit, _, jsonWriter) = await ServerCommandTestHost.InvokeAsync(
            NewServerNoOp(), new[] { "--output", "json", "server", "logs" });

        Assert.Equal(2, exit);
        Assert.Contains("does not support --output json", jsonWriter.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Logs_FollowMode_StreamsAppendedLines()
    {
        using var home = new FoundryHomeScope();
        var logsDir = Path.Combine(home.Home, DaemonPaths.LogsDirectoryName);
        Directory.CreateDirectory(logsDir);
        var logPath = Path.Combine(logsDir, "foundrylocald-2025-01-01.log");
        await File.WriteAllLinesAsync(logPath, new[] { "snapshot" });

        var fakeTailer = new FakeTailer();
        fakeTailer.AppendChunks.Add("appended-1\n");
        fakeTailer.AppendChunks.Add("appended-2\n");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var task = ServerCommandTestHost.InvokeAsync(
            NewServerNoOp(),
            new[] { "server", "logs", "--follow" },
            tailer: fakeTailer);

        // The fake tailer's FollowAsync exits naturally once it has yielded
        // its scripted chunks — no need to manually cancel.
        var (exit, console, _) = await task;

        Assert.Equal(0, exit);
        Assert.Contains("snapshot", console.Output);
        Assert.Contains("appended-1", console.Output);
        Assert.Contains("appended-2", console.Output);
    }

    [Fact]
    public async Task Logs_FollowMode_StreamsAppendedLinesFromAllSources()
    {
        using var home = new FoundryHomeScope();
        var logsDir = Path.Combine(home.Home, DaemonPaths.LogsDirectoryName);
        Directory.CreateDirectory(logsDir);
        var daemonPath = Path.Combine(logsDir, "foundrylocald-2025-01-01.log");
        var sdkManagedPath = Path.Combine(logsDir, "foundry20250101.log");
        await File.WriteAllLinesAsync(daemonPath, new[] { "daemon-snapshot" });
        await File.WriteAllLinesAsync(sdkManagedPath, new[] { "sdk-snapshot" });

        var fakeTailer = new PathScopedFakeTailer();
        fakeTailer.ChunksFor[daemonPath] = new[] { "daemon-appended\n" };
        fakeTailer.ChunksFor[sdkManagedPath] = new[] { "sdk-appended\n" };

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(
            NewServerNoOp(),
            new[] { "server", "logs", "--follow" },
            tailer: fakeTailer);

        Assert.Equal(0, exit);
        Assert.Contains("daemon-snapshot", console.Output);
        Assert.Contains("sdk-snapshot", console.Output);
        Assert.Contains("daemon-appended", console.Output);
        Assert.Contains("sdk-appended", console.Output);
    }

    [Theory]
    [InlineData("foundrylocald-")]
    [InlineData("foundry_local_")]
    public async Task Logs_FollowMode_DrainsOldLogAndReadsRotationsFromTheBeginning(string prefix)
    {
        using var home = new FoundryHomeScope(separateConfigHome: true);
        var logsDir = Path.Combine(home.ConfigHome, "logs");
        var legacyDir = Path.Combine(home.Home, "logs");
        Directory.CreateDirectory(logsDir);
        Directory.CreateDirectory(legacyDir);
        var initialPath = Path.Combine(logsDir, $"{prefix}2025-01-01.log");
        await File.WriteAllTextAsync(initialPath, "old-snapshot\n");

        var tailer = new RotatingTailer(async () =>
        {
            await File.AppendAllTextAsync(initialPath, "last-old\n");
            await File.WriteAllTextAsync(Path.Combine(logsDir, $"{prefix}2025-01-02-backup.log"), "not-a-rotation\n");
            await File.WriteAllTextAsync(Path.Combine(legacyDir, $"{prefix}2025-01-02.log"), "unrelated-rotation\n");
            await File.WriteAllTextAsync(Path.Combine(logsDir, $"{prefix}2025-01-03.log"), "first-rotated\n");
            await File.WriteAllTextAsync(Path.Combine(logsDir, $"{prefix}2025-01-04.log"), "second-rotated\n");
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        var (exit, console, _) = await ServerCommandTestHost.InvokeAsync(
            NewServerNoOp(), ["server", "logs", "--follow"], tailer: tailer, cancellationToken: cts.Token);

        Assert.Equal(0, exit);
        Assert.Equal(new[] { "old-snapshot", "last-old", "first-rotated", "second-rotated" },
            console.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Skip(1));
    }

    private sealed class RotatingTailer(Func<Task> rotate) : ILogTailer
    {
        private readonly FileLogTailer _tailer = new(TimeSpan.FromMilliseconds(10));

        public Task<LogSnapshot> ReadLastLinesAsync(string path, int lines, CancellationToken cancellationToken)
            => _tailer.ReadLastLinesAsync(path, lines, cancellationToken);

        public async IAsyncEnumerable<string> FollowAsync(
            string path, long offset, Func<string, string?>? findSuccessor, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await rotate();
            await foreach (var chunk in _tailer.FollowAsync(path, offset, findSuccessor, cancellationToken))
            {
                yield return chunk;
                if (chunk == "second-rotated\n") yield break;
            }
        }
    }

    private sealed class PathScopedFakeTailer : ILogTailer
    {
        public Dictionary<string, IReadOnlyList<string>> ChunksFor { get; } = new();

        public Task<LogSnapshot> ReadLastLinesAsync(string path, int lines, CancellationToken cancellationToken)
            => new FileLogTailer().ReadLastLinesAsync(path, lines, cancellationToken);

        public async IAsyncEnumerable<string> FollowAsync(
            string path, long offset, Func<string, string?>? findSuccessor, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            if (!ChunksFor.TryGetValue(path, out var chunks)) yield break;
            foreach (var chunk in chunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return chunk;
            }
        }
    }

    private sealed class FakeTailer : ILogTailer
    {
        public List<string> AppendChunks { get; } = new();

        public Task<LogSnapshot> ReadLastLinesAsync(string path, int lines, CancellationToken cancellationToken)
        {
            // Defer to the production tailer for snapshot — keeps the
            // happy-path read consistent with what the user sees.
            return new FileLogTailer().ReadLastLinesAsync(path, lines, cancellationToken);
        }

        public async IAsyncEnumerable<string> FollowAsync(
            string path, long offset, Func<string, string?>? findSuccessor, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            foreach (var chunk in AppendChunks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await Task.Yield();
                yield return chunk;
            }
        }
    }
}
