// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Daemon;

namespace Foundry.Daemon.Tests;

/// <summary>
/// DaemonHost ↔ lifecycle wiring tests.
///
/// Drives the internal <see cref="DaemonHost.RunAsync(string[], TextWriter, DaemonHost.DaemonLifecycleRunner, CancellationToken)"/>
/// overload with an injected lifecycle delegate so we can assert the host:
///   1. Writes the banner BEFORE invoking the lifecycle.
///   2. Passes the parsed <c>--log-level</c> through to the lifecycle.
///   3. Returns the lifecycle's exit code unchanged.
///   4. Propagates the cancellation token (Ctrl+C from <see cref="Program.Main"/>).
/// </summary>
public class DaemonHostLifecycleTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task Lifecycle_Receives_ParsedLogLevel_AndBannerIsWrittenFirst()
    {
        using var stdout = new StringWriter();
        Foundry.Daemon.Lifecycle.DaemonRuntimeOptions? captured = null;
        string bannerAtCall = string.Empty;

        var exit = await DaemonHost.RunAsync(
            ["--log-level", "debug"],
            stdout,
            (options, _, _) =>
            {
                captured = options;
                bannerAtCall = stdout.ToString();
                return Task.FromResult(0);
            });

        Assert.Equal(0, exit);
        Assert.NotNull(captured);
        Assert.Equal(LogLevel.Debug, captured!.Level);
        Assert.True(captured.LogLevelSpecified);
        Assert.Contains("foundrylocald ", bannerAtCall, StringComparison.Ordinal);
        Assert.Contains("log-level=debug", bannerAtCall, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Lifecycle_DefaultsToInfo_WhenNoLogLevelGiven()
    {
        using var stdout = new StringWriter();
        Foundry.Daemon.Lifecycle.DaemonRuntimeOptions? captured = null;

        await DaemonHost.RunAsync(
            [],
            stdout,
            (options, _, _) => { captured = options; return Task.FromResult(0); });

        Assert.Equal(LogLevel.Info, captured!.Level);
        Assert.False(captured.LogLevelSpecified);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Lifecycle_DetectsLogLevelToken_WhenEqualsFormUsed()
    {
        using var stdout = new StringWriter();
        Foundry.Daemon.Lifecycle.DaemonRuntimeOptions? captured = null;

        await DaemonHost.RunAsync(
            ["--log-level=debug"],
            stdout,
            (options, _, _) => { captured = options; return Task.FromResult(0); });

        Assert.Equal(LogLevel.Debug, captured!.Level);
        Assert.True(captured.LogLevelSpecified);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Lifecycle_ExitCode_IsReturnedUnchanged()
    {
        using var stdout = new StringWriter();

        var exit = await DaemonHost.RunAsync(
            [],
            stdout,
            (_, _, _) => Task.FromResult(70));

        Assert.Equal(70, exit);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Lifecycle_AlreadyRunningExitCode_PropagatedThroughHost()
    {
        using var stdout = new StringWriter();

        var exit = await DaemonHost.RunAsync(
            [],
            stdout,
            (_, _, _) => Task.FromResult(75));    // EX_TEMPFAIL — bind contention

        Assert.Equal(75, exit);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Lifecycle_CancellationToken_IsForwarded()
    {
        using var stdout = new StringWriter();
        using var cts = new CancellationTokenSource();

        var lifecycleStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var hostTask = DaemonHost.RunAsync(
            [],
            stdout,
            async (_, _, ct) =>
            {
                lifecycleStarted.TrySetResult(true);
                try
                {
                    await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, ct);
                    return 0;
                }
                catch (OperationCanceledException)
                {
                    return 99;
                }
            },
            cts.Token);

        await lifecycleStarted.Task;
        cts.Cancel();
        var exit = await hostTask;

        Assert.Equal(99, exit);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Lifecycle_NotInvoked_OnArgParseFailure()
    {
        using var stdout = new StringWriter();
        var invocations = 0;

        var exit = await DaemonHost.RunAsync(
            ["--log-level", "trace"],
            stdout,
            (_, _, _) => { invocations++; return Task.FromResult(0); });

        Assert.NotEqual(0, exit);
        Assert.Equal(0, invocations);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_NullLifecycle_Throws()
    {
        using var stdout = new StringWriter();

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => DaemonHost.RunAsync([], stdout, lifecycle: null!, CancellationToken.None));
    }

    // --- New: --port / --idle-timeout plumbing -----------------------------

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Lifecycle_Receives_ParsedPortOption()
    {
        using var stdout = new StringWriter();
        Foundry.Daemon.Lifecycle.DaemonRuntimeOptions? captured = null;

        await DaemonHost.RunAsync(
            ["--port", "6000"],
            stdout,
            (options, _, _) => { captured = options; return Task.FromResult(0); });

        Assert.NotNull(captured);
        Assert.Equal(6000, captured!.PortOverride);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Lifecycle_Receives_ParsedPortOption_ShortAlias()
    {
        using var stdout = new StringWriter();
        Foundry.Daemon.Lifecycle.DaemonRuntimeOptions? captured = null;

        await DaemonHost.RunAsync(
            ["-p", "5500"],
            stdout,
            (options, _, _) => { captured = options; return Task.FromResult(0); });

        Assert.Equal(5500, captured!.PortOverride);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Lifecycle_Receives_ParsedIdleTimeoutOption()
    {
        using var stdout = new StringWriter();
        Foundry.Daemon.Lifecycle.DaemonRuntimeOptions? captured = null;

        await DaemonHost.RunAsync(
            ["--idle-timeout", "15"],
            stdout,
            (options, _, _) => { captured = options; return Task.FromResult(0); });

        Assert.Equal(TimeSpan.FromMinutes(15), captured!.IdleTimeout);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Lifecycle_DefaultsForPortAndIdleTimeoutAreUnset()
    {
        using var stdout = new StringWriter();
        Foundry.Daemon.Lifecycle.DaemonRuntimeOptions? captured = null;

        await DaemonHost.RunAsync(
            [],
            stdout,
            (options, _, _) => { captured = options; return Task.FromResult(0); });

        Assert.Null(captured!.PortOverride);
        Assert.Null(captured.IdleTimeout);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [Trait("Category", "Unit")]
    public async Task Lifecycle_NonPositiveIdleTimeout_TreatedAsUnset(int minutes)
    {
        using var stdout = new StringWriter();
        Foundry.Daemon.Lifecycle.DaemonRuntimeOptions? captured = null;

        await DaemonHost.RunAsync(
            ["--idle-timeout", minutes.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            stdout,
            (options, _, _) => { captured = options; return Task.FromResult(0); });

        Assert.Null(captured!.IdleTimeout);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(70000)]
    [Trait("Category", "Unit")]
    public async Task InvalidPort_ReturnsExit2_AndDoesNotInvokeLifecycle(int port)
    {
        using var stdout = new StringWriter();
        var invocations = 0;

        var exit = await DaemonHost.RunAsync(
            ["--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            stdout,
            (_, _, _) => { invocations++; return Task.FromResult(0); });

        Assert.Equal(2, exit);
        Assert.Equal(0, invocations);
        Assert.Contains("0..65535", stdout.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(65535)]
    [InlineData(8080)]
    [Trait("Category", "Unit")]
    public async Task ValidPort_InvokesLifecycle(int port)
    {
        using var stdout = new StringWriter();
        var invocations = 0;

        await DaemonHost.RunAsync(
            ["--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            stdout,
            (_, _, _) => { invocations++; return Task.FromResult(0); });

        Assert.Equal(1, invocations);
    }
}
