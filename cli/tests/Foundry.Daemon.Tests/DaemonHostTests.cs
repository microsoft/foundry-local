// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.RegularExpressions;
using Foundry.Daemon;

namespace Foundry.Daemon.Tests;

/// <summary>
/// Arg parsing + host wire-up tests.
///
/// Drives <see cref="DaemonHost.RunAsync(string[], TextWriter, CancellationToken)"/>
/// with an explicit <see cref="StringWriter"/> seam so we don't depend on the
/// process-global <see cref="Console.Out"/>.
/// </summary>
public class DaemonHostTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_NoArgs_ExitsZero()
    {
        using var stdout = new StringWriter();

        var exitCode = await DaemonHost.RunAsync([], stdout, CancellationToken.None);

        Assert.Equal(0, exitCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_NoArgs_DefaultsLogLevelToInfo()
    {
        using var stdout = new StringWriter();

        await DaemonHost.RunAsync([], stdout, CancellationToken.None);

        Assert.Contains("log-level=info", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WritesStartupBannerWithProductName()
    {
        using var stdout = new StringWriter();

        await DaemonHost.RunAsync([], stdout, CancellationToken.None);

        Assert.StartsWith("foundrylocald ", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains(" starting ", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_BannerIncludesSemverVersion()
    {
        using var stdout = new StringWriter();

        await DaemonHost.RunAsync([], stdout, CancellationToken.None);

        // Banner shape: "foundrylocald <semver> starting (log-level=<level>)"
        Assert.Matches(
            new Regex(@"^foundrylocald \d+\.\d+\.\d+(\S*)? starting \(log-level=(debug|info|warn|error)\)\s*$"),
            stdout.ToString());
    }

    [Theory]
    [InlineData("debug")]
    [InlineData("info")]
    [InlineData("warn")]
    [InlineData("error")]
    [Trait("Category", "Unit")]
    public async Task RunAsync_LogLevelOption_RoundTripsThroughBanner(string level)
    {
        using var stdout = new StringWriter();

        var exitCode = await DaemonHost.RunAsync(["--log-level", level], stdout, CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Contains($"log-level={level}", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_LogLevelOption_AcceptsCaseInsensitive()
    {
        using var stdout = new StringWriter();

        var exitCode = await DaemonHost.RunAsync(["--log-level", "DEBUG"], stdout, CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Contains("log-level=debug", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_UnknownLogLevel_ReturnsNonZeroExitCode()
    {
        using var stdout = new StringWriter();

        var exitCode = await DaemonHost.RunAsync(["--log-level", "trace"], stdout, CancellationToken.None);

        // Parser-level error (System.CommandLine returns a non-zero code).
        // We don't assert a specific number — the daemon's error-exit
        // contract is owned by lifecycle tests; here we only care that the
        // banner did not run on the bad-arg path.
        Assert.NotEqual(0, exitCode);
        Assert.DoesNotContain("starting", stdout.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_NullArgs_Throws()
    {
        using var stdout = new StringWriter();

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => DaemonHost.RunAsync(null!, stdout, CancellationToken.None));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_NullStdout_Throws()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => DaemonHost.RunAsync([], null!, CancellationToken.None));
    }
}
