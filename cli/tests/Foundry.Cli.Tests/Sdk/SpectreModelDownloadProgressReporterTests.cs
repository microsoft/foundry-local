// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Sdk;
using Foundry.Core.Platform;
using NSubstitute;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Sdk;

/// <summary>
/// Behavioural tests for <see cref="SpectreModelDownloadProgressReporter"/>.
/// Mirrors the EP-download reporter test suite — same noise-suppression
/// contract, same exception/cancellation semantics, same null-arg checks.
/// </summary>
[Trait("Category", "Unit")]
public sealed class SpectreModelDownloadProgressReporterTests
{
    [Fact]
    public async Task TrackAsync_WrapsDownloadInNativeOnlySuppression()
    {
        var noise = Substitute.For<INoiseSuppressor>();
        var scope = Substitute.For<IDisposable>();
        noise.SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly).Returns(scope);

        var console = new TestConsole().Width(120);
        var reporter = new SpectreModelDownloadProgressReporter(console, noise);

        var ran = false;
        await reporter.TrackAsync("phi-4-mini", totalBytes: 1024L * 1024L, progress =>
        {
            progress.Report(50d);
            progress.Report(100d);
            ran = true;
            return Task.CompletedTask;
        });

        Assert.True(ran);
        noise.Received(1).SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly);
        scope.Received(1).Dispose();
        // Full-suppression overload would silence Spectre's writer too.
        noise.DidNotReceive().SuppressNativeOutput();
    }

    [Fact]
    public async Task TrackAsync_UnknownTotalSize_StillCompletesCleanly()
    {
        var noise = Substitute.For<INoiseSuppressor>();
        noise.SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly).Returns(Substitute.For<IDisposable>());
        var reporter = new SpectreModelDownloadProgressReporter(new TestConsole(), noise);

        await reporter.TrackAsync("phi-4-mini", totalBytes: null, progress =>
        {
            progress.Report(25d);
            progress.Report(75d);
            return Task.CompletedTask;
        });
        // Test passes if no exception is thrown.
    }

    [Fact]
    public async Task TrackAsync_OutOfRangePercentages_AreClampedAndDoNotThrow()
    {
        var noise = Substitute.For<INoiseSuppressor>();
        noise.SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly).Returns(Substitute.For<IDisposable>());
        var reporter = new SpectreModelDownloadProgressReporter(new TestConsole(), noise);

        await reporter.TrackAsync("phi-4-mini", totalBytes: 1000L, progress =>
        {
            progress.Report(-5d);
            progress.Report(double.NaN);
            progress.Report(200d);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task TrackAsync_DownloadException_PropagatesAndStillDisposesScope()
    {
        var noise = Substitute.For<INoiseSuppressor>();
        var scope = Substitute.For<IDisposable>();
        noise.SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly).Returns(scope);
        var reporter = new SpectreModelDownloadProgressReporter(new TestConsole(), noise);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            reporter.TrackAsync("phi-4-mini", totalBytes: 100L, _ => throw new InvalidOperationException("boom")));

        scope.Received(1).Dispose();
    }

    [Fact]
    public async Task TrackAsync_RendersLabelInOutput()
    {
        var noise = Substitute.For<INoiseSuppressor>();
        noise.SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly).Returns(Substitute.For<IDisposable>());
        var console = new TestConsole().Width(120);
        var reporter = new SpectreModelDownloadProgressReporter(console, noise);

        await reporter.TrackAsync("phi-4-mini", totalBytes: 2048L, progress =>
        {
            progress.Report(100d);
            return Task.CompletedTask;
        });

        Assert.Contains("phi-4-mini", console.Output);
    }

    [Fact]
    public void Constructor_Rejects_Null_Arguments()
    {
        var noise = Substitute.For<INoiseSuppressor>();
        Assert.Throws<ArgumentNullException>(() =>
            new SpectreModelDownloadProgressReporter(new TestConsole(), null!));
        Assert.Throws<ArgumentNullException>(() =>
            new SpectreModelDownloadProgressReporter((IAnsiConsole)null!, noise));
    }

    [Fact]
    public async Task TrackAsync_Rejects_Null_Arguments()
    {
        var noise = Substitute.For<INoiseSuppressor>();
        noise.SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly).Returns(Substitute.For<IDisposable>());
        var reporter = new SpectreModelDownloadProgressReporter(new TestConsole(), noise);

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            reporter.TrackAsync(null!, 1L, _ => Task.CompletedTask));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            reporter.TrackAsync("phi-4-mini", 1L, null!));
    }
}
