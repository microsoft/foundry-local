// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Sdk;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk;
using NSubstitute;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class DaemonStartupProgressReporterAdapterTests
{
    [Fact]
    public async Task TrackAsync_UsesDaemonEpListAndForwardsProviderProgress()
    {
        var epReporter = new RecordingEpDownloadProgressReporter();
        var adapter = new DaemonStartupProgressReporterAdapter(epReporter, new TestConsole());

        await adapter.TrackAsync(startupProgress =>
        {
            startupProgress.Report(new DaemonStartupEvent
            {
                Kind = "ep-list",
                State = DaemonState.Initializing,
                EpNames = ["CUDAExecutionProvider", "QNNExecutionProvider"],
            });
            startupProgress.Report(new DaemonStartupEvent
            {
                Kind = "ep-progress",
                State = DaemonState.Initializing,
                EpName = "CUDAExecutionProvider",
                Percent = 25d,
            });
            startupProgress.Report(new DaemonStartupEvent
            {
                Kind = "ep-progress",
                State = DaemonState.Initializing,
                EpName = "QNNExecutionProvider",
                Percent = 75d,
            });
            return Task.CompletedTask;
        });

        Assert.Equal(["CUDAExecutionProvider", "QNNExecutionProvider"], epReporter.InitialEpNames);
        Assert.Collection(
            epReporter.Reports,
            report =>
            {
                Assert.Equal("CUDAExecutionProvider", report.Name);
                Assert.Equal(25d, report.Percent);
            },
            report =>
            {
                Assert.Equal("QNNExecutionProvider", report.Name);
                Assert.Equal(75d, report.Percent);
            });
    }

    [Fact]
    public void OnSpawnStarted_RendersStartingFoundryLocalServerHeader()
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = false;
        console.Profile.Width = 200;
        var adapter = new DaemonStartupProgressReporterAdapter(
            new RecordingEpDownloadProgressReporter(),
            console);

        adapter.OnSpawnStarted();

        Assert.Contains("Starting Foundry Local server", console.Output);
    }

    [Fact]
    public void OnSpawnStarted_IsIdempotent_RendersHeaderOnlyOnce()
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = false;
        console.Profile.Width = 200;
        var adapter = new DaemonStartupProgressReporterAdapter(
            new RecordingEpDownloadProgressReporter(),
            console);

        adapter.OnSpawnStarted();
        adapter.OnSpawnStarted();
        adapter.OnSpawnStarted();

        // "Starting Foundry Local server" must appear exactly once even
        // with concurrent service-side spawn detections in the same
        // invocation.
        var occurrences = console.Output.Split("Starting Foundry Local server").Length - 1;
        Assert.Equal(1, occurrences);
    }

    [Fact]
    public async Task TrackAsync_AfterOnSpawnStarted_SuppressesEpHeader()
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = false;
        console.Profile.Width = 200;

        // Use the production EP reporter so the SuppressHeaderOnce hook is
        // exercised — substituting a fake would short-circuit it.
        var noise = NSubstitute.Substitute.For<Foundry.Core.Platform.INoiseSuppressor>();
        noise.SuppressNativeOutput(NSubstitute.Arg.Any<Foundry.Core.Platform.NoiseSuppressionLayers>())
            .Returns(NSubstitute.Substitute.For<IDisposable>());
        var ep = new SpectreEpDownloadProgressReporter(console, noise);
        var adapter = new DaemonStartupProgressReporterAdapter(ep, console);

        adapter.OnSpawnStarted();
        await adapter.TrackAsync(progress =>
        {
            progress.Report(new DaemonStartupEvent
            {
                Kind = "ep-list",
                State = DaemonState.Initializing,
                EpNames = ["CUDAExecutionProvider"],
            });
            progress.Report(new DaemonStartupEvent
            {
                Kind = "ep-progress",
                State = DaemonState.Initializing,
                EpName = "CUDAExecutionProvider",
                Percent = 100d,
            });
            return Task.CompletedTask;
        });

        // The EP reporter's own "Setting up execution providers" header is
        // suppressed when the spawn header was already on screen — that's
        // what avoids the "■ ... ■ ..." double-header look.
        Assert.DoesNotContain("Setting up execution providers", console.Output);
    }

    [Fact]
    public void OnSpawnReady_AfterOnSpawnStarted_RendersLabeledPublicAndLocalApiUrls()
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = false;
        console.Profile.Width = 200;
        var adapter = new DaemonStartupProgressReporterAdapter(
            new RecordingEpDownloadProgressReporter(),
            console);

        adapter.OnSpawnStarted();
        adapter.OnSpawnReady(new[] { "http://127.0.0.1:55796" });

        Assert.Contains("Server ready", console.Output);
        Assert.Contains("Public Catalog API", console.Output);
        Assert.Contains("http://127.0.0.1:55796/v1/", console.Output);
        Assert.Contains("Local Catalog (BYOM) API", console.Output);
        Assert.Contains("http://127.0.0.1:55796/catalogs/local/v1/", console.Output);
    }

    [Fact]
    public void OnSpawnReady_RendersAllUrls_WhenSdkReportsMultiple()
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = false;
        console.Profile.Width = 200;
        var adapter = new DaemonStartupProgressReporterAdapter(
            new RecordingEpDownloadProgressReporter(),
            console);

        adapter.OnSpawnStarted();
        adapter.OnSpawnReady(new[] { "http://127.0.0.1:51420", "http://localhost:51420" });

        Assert.Contains("http://127.0.0.1:51420", console.Output);
        Assert.Contains("http://localhost:51420", console.Output);
    }

    [Fact]
    public void OnSpawnReady_WithNullUrls_RendersServerReady_WithoutUrlSuffix()
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = false;
        console.Profile.Width = 200;
        var adapter = new DaemonStartupProgressReporterAdapter(
            new RecordingEpDownloadProgressReporter(),
            console);

        adapter.OnSpawnStarted();
        adapter.OnSpawnReady(webUrls: null);

        Assert.Contains("Server ready", console.Output);
        Assert.DoesNotContain("http://", console.Output);
    }

    [Fact]
    public void OnSpawnReady_WithoutOnSpawnStarted_RendersNothing()
    {
        // Already-running daemon path: gateway's TryConnect succeeded so
        // OnSpawnStarted was never called. OnSpawnReady must be a no-op —
        // the daemon was ready before this CLI ran, no narration needed.
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = false;
        console.Profile.Width = 200;
        var adapter = new DaemonStartupProgressReporterAdapter(
            new RecordingEpDownloadProgressReporter(),
            console);

        adapter.OnSpawnReady(new[] { "http://127.0.0.1:51420" });

        Assert.DoesNotContain("Server ready", console.Output);
        Assert.DoesNotContain("http://127.0.0.1:51420", console.Output);
    }

    [Fact]
    public void OnSpawnReady_IsIdempotent_RendersOnlyOnce()
    {
        // Multiple IPC services in the same CLI invocation may both call
        // OnSpawnReady (e.g. catalog then chat after a fresh spawn). Only
        // the first should render — the rest are no-ops.
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = false;
        console.Profile.Width = 200;
        var adapter = new DaemonStartupProgressReporterAdapter(
            new RecordingEpDownloadProgressReporter(),
            console);

        adapter.OnSpawnStarted();
        adapter.OnSpawnReady(new[] { "http://127.0.0.1:51420" });
        adapter.OnSpawnReady(new[] { "http://127.0.0.1:51420" });
        adapter.OnSpawnReady(new[] { "http://127.0.0.1:51420" });

        var occurrences = console.Output.Split("Server ready").Length - 1;
        Assert.Equal(1, occurrences);
    }

    private sealed class RecordingEpDownloadProgressReporter : IEpDownloadProgressReporter
    {
        public IReadOnlyList<string> InitialEpNames { get; private set; } = [];
        public List<(string Name, double Percent)> Reports { get; } = [];

        public Task TrackAsync(
            IReadOnlyList<string> epNames,
            Func<Action<string, double>, Task> download,
            CancellationToken cancellationToken = default)
        {
            InitialEpNames = epNames.ToArray();
            return download((name, percent) => Reports.Add((name, percent)));
        }
    }
}
