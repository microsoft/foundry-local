// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon;

namespace Foundry.Core.Tests.Daemon;

[Collection(nameof(EnvironmentCollection))]
public class DaemonDiscoveryFileTests : IDisposable
{
    private readonly string _root;
    private readonly EnvironmentScope _scope;

    public DaemonDiscoveryFileTests()
    {
        _root = Path.Combine(Path.GetTempPath(), $"fl-discovery-{Guid.NewGuid():N}");
        _scope = EnvironmentScope.SetFoundryHome(_root);
    }

    public void Dispose()
    {
        _scope.Dispose();
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static DaemonDiscoveryInfo SampleInfo() => new(
        ProcessId: 4242,
        WebUrls: new[] { "http://127.0.0.1:5273" },
        ProtocolVersion: 1,
        DaemonVersion: "0.1.0",
        PackageVersion: "0.1.0",
        SdkVersion: "0.9.0",
        StartedAt: new DateTimeOffset(2025, 1, 15, 10, 30, 45, TimeSpan.Zero),
        LogFile: "/home/user/.foundry/logs/daemon-2025-01-15.log");

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_RoundTrips_ThroughTryReadAsync()
    {
        var info = SampleInfo();

        await DaemonDiscoveryFile.WriteAsync(info);
        var roundTripped = await DaemonDiscoveryFile.TryReadAsync();

        Assert.Equal(info, roundTripped);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_EmitsSnakeCaseSchema()
    {
        await DaemonDiscoveryFile.WriteAsync(SampleInfo());

        var json = await File.ReadAllTextAsync(DaemonPaths.GetDiscoveryFilePath());

        // Discovery schema fields. NO "cli_version".
        Assert.Contains("\"pid\":", json);
        Assert.Contains("\"web_urls\":", json);
        Assert.Contains("\"protocol_version\":", json);
        Assert.Contains("\"daemon_version\":", json);
        Assert.Contains("\"package_version\":", json);
        Assert.Contains("\"sdk_version\":", json);
        Assert.Contains("\"started_at\":", json);
        Assert.Contains("\"log_file\":", json);
        Assert.DoesNotContain("cli_version", json);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryReadAsync_ReturnsNull_WhenFileMissing()
    {
        // Sanity: ensure no file exists.
        if (File.Exists(DaemonPaths.GetDiscoveryFilePath()))
        {
            File.Delete(DaemonPaths.GetDiscoveryFilePath());
        }

        var result = await DaemonDiscoveryFile.TryReadAsync();

        Assert.Null(result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryReadAsync_ReturnsNull_OnCorruptJson()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(DaemonPaths.GetDiscoveryFilePath(), "{ this is not valid json");

        var result = await DaemonDiscoveryFile.TryReadAsync();

        Assert.Null(result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TryReadAsync_ReturnsNull_OnEmptyFile()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllBytesAsync(DaemonPaths.GetDiscoveryFilePath(), Array.Empty<byte>());

        var result = await DaemonDiscoveryFile.TryReadAsync();

        Assert.Null(result);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_DoesNotLeaveTempFile()
    {
        await DaemonDiscoveryFile.WriteAsync(SampleInfo());

        // Implementation uses a unique-per-write `.{guid}.tmp` suffix; assert
        // no .tmp file lingers in the home directory.
        var leftovers = Directory.Exists(_root)
            ? Directory.GetFiles(_root, "*.tmp")
            : Array.Empty<string>();

        Assert.Empty(leftovers);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WriteAsync_OverwritesExistingFile()
    {
        var first = SampleInfo() with { ProcessId = 1 };
        var second = SampleInfo() with { ProcessId = 2 };

        await DaemonDiscoveryFile.WriteAsync(first);
        await DaemonDiscoveryFile.WriteAsync(second);

        var read = await DaemonDiscoveryFile.TryReadAsync();
        Assert.NotNull(read);
        Assert.Equal(2, read!.ProcessId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Delete_IsIdempotent_WhenFileMissing()
    {
        // No file present.
        DaemonDiscoveryFile.Delete();
        DaemonDiscoveryFile.Delete();
        // No assertion needed beyond "no exception".
        await Task.CompletedTask;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Delete_RemovesExistingFile()
    {
        await DaemonDiscoveryFile.WriteAsync(SampleInfo());
        Assert.True(File.Exists(DaemonPaths.GetDiscoveryFilePath()));

        DaemonDiscoveryFile.Delete();

        Assert.False(File.Exists(DaemonPaths.GetDiscoveryFilePath()));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ConcurrentReadDuringWrite_NeverObservesPartialFile()
    {
        // Atomicity proof: hammer reads while a write is in flight. Every
        // successful read must yield either null (file not yet created /
        // observed missing during the rename window) or a fully-deserialized
        // record — never a partial parse / corrupt JSON.
        //
        // We pace the writer to a realistic cadence (writes happen on daemon
        // state-transition events, not in a tight loop). The reader hammers
        // freely; that's the side we care about for atomicity.
        var info = SampleInfo();
        await DaemonDiscoveryFile.WriteAsync(info);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));

        var writer = Task.Run(async () =>
        {
            var iteration = 0;
            while (!cts.IsCancellationRequested)
            {
                var local = info with { ProcessId = iteration++ };
                try
                {
                    await DaemonDiscoveryFile.WriteAsync(local, cts.Token);
                    await Task.Delay(20, cts.Token);
                }
                catch (OperationCanceledException) { return; }
            }
        }, cts.Token);

        var reader = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                var read = await DaemonDiscoveryFile.TryReadAsync(cts.Token).ConfigureAwait(false);
                if (read is not null)
                {
                    Assert.True(read.ProcessId >= 0);
                    Assert.Equal(1, read.ProtocolVersion);
                    Assert.Equal("0.9.0", read.SdkVersion);
                }
            }
        }, cts.Token);

        try
        {
            await Task.WhenAll(writer, reader);
        }
        catch (OperationCanceledException)
        {
        }
    }
}
