// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Sdk;
using Foundry.Core.Platform;
using NSubstitute;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Sdk;

/// <summary>
/// Behavioural tests for <see cref="SpectreEpDownloadProgressReporter"/>. We
/// avoid touching the live console by injecting <see cref="TestConsole"/>; the
/// noise suppressor is substituted so we can assert it's invoked with the
/// correct layer mask (<see cref="NoiseSuppressionLayers.NativeOnly"/>).
/// </summary>
[Trait("Category", "Unit")]
public sealed class SpectreEpDownloadProgressReporterTests
{
    [Fact]
    public async Task TrackAsync_NonEmpty_WrapsDownloadInNativeOnlySuppression()
    {
        var noise = Substitute.For<INoiseSuppressor>();
        var scope = Substitute.For<IDisposable>();
        noise.SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly).Returns(scope);

        var console = new TestConsole().Width(120);
        var reporter = new SpectreEpDownloadProgressReporter(console, noise);

        var ran = false;
        await reporter.TrackAsync(
            new[] { "CUDAExecutionProvider", "QNNExecutionProvider" },
            cb =>
            {
                cb("CUDAExecutionProvider", 50d);
                cb("QNNExecutionProvider", 100d);
                ran = true;
                return Task.CompletedTask;
            });

        Assert.True(ran);
        Assert.Contains("Setting up execution providers", console.Output);
        Assert.DoesNotContain("to download", console.Output);
        noise.Received(1).SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly);
        scope.Received(1).Dispose();
        // The full-suppression overload would silence Spectre too — must never
        // be used by this reporter.
        noise.DidNotReceive().SuppressNativeOutput();
    }

    [Fact]
    public async Task TrackAsync_Empty_StillSuppressesNativeNoise()
    {
        var noise = Substitute.For<INoiseSuppressor>();
        var scope = Substitute.For<IDisposable>();
        noise.SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly).Returns(scope);

        var console = new TestConsole();
        var reporter = new SpectreEpDownloadProgressReporter(console, noise);

        var ran = false;
        await reporter.TrackAsync(
            Array.Empty<string>(),
            cb =>
            {
                // The no-op callback must be safely invokable even with no
                // tracked EPs.
                cb("anything", 99d);
                ran = true;
                return Task.CompletedTask;
            });

        Assert.True(ran);
        noise.Received(1).SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly);
        scope.Received(1).Dispose();
    }

    [Fact]
    public async Task TrackAsync_OutOfRangePercent_IsClampedAndDoesNotThrow()
    {
        var noise = Substitute.For<INoiseSuppressor>();
        noise.SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly).Returns(Substitute.For<IDisposable>());

        var console = new TestConsole();
        var reporter = new SpectreEpDownloadProgressReporter(console, noise);

        await reporter.TrackAsync(
            new[] { "CUDAExecutionProvider" },
            cb =>
            {
                cb("CUDAExecutionProvider", -1d);    // below floor
                cb("CUDAExecutionProvider", 1234d); // above ceiling
                cb("UnknownProvider", 42d);          // unknown EP must be ignored, not throw
                return Task.CompletedTask;
            });
        // No assertion needed — the test passes as long as no exception is thrown.
    }

    [Fact]
    public async Task TrackAsync_DownloadException_PropagatesAndStillDisposesScope()
    {
        var noise = Substitute.For<INoiseSuppressor>();
        var scope = Substitute.For<IDisposable>();
        noise.SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly).Returns(scope);

        var console = new TestConsole();
        var reporter = new SpectreEpDownloadProgressReporter(console, noise);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reporter.TrackAsync(
                new[] { "CUDAExecutionProvider" },
                _ => throw new InvalidOperationException("boom")));

        scope.Received(1).Dispose();
    }

    [Fact]
    public void Constructor_Rejects_Null_Arguments()
    {
        var noise = Substitute.For<INoiseSuppressor>();
        var console = new TestConsole();

        Assert.Throws<ArgumentNullException>(() =>
            new SpectreEpDownloadProgressReporter(console, null!));
        Assert.Throws<ArgumentNullException>(() =>
            new SpectreEpDownloadProgressReporter((IAnsiConsole)null!, noise));
    }

    [Fact]
    public async Task TrackAsync_Rejects_Null_Arguments()
    {
        var noise = Substitute.For<INoiseSuppressor>();
        noise.SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly).Returns(Substitute.For<IDisposable>());
        var reporter = new SpectreEpDownloadProgressReporter(new TestConsole(), noise);

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            reporter.TrackAsync(null!, _ => Task.CompletedTask));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            reporter.TrackAsync(Array.Empty<string>(), null!));
    }
}
