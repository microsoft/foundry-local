// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Threading.Channels;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Sdk;
using Foundry.DaemonClient.Progress;
using Spectre.Console;

namespace Foundry.Cli.Sdk;

internal sealed class DaemonStartupProgressReporterAdapter : IDaemonStartupProgressReporter
{
    // Same blue used by SpectreEpDownloadProgressReporter / TextRenderer for
    // the "■ note:" / "■ Setting up..." headers — keeps the visual language
    // consistent across the whole startup affordance.
    private const string InfoColorMarkup = "#2563EB";

    private readonly IEpDownloadProgressReporter _epReporter;
    private readonly IAnsiConsole _console;
    private int _bannerRendered;

    public DaemonStartupProgressReporterAdapter(IEpDownloadProgressReporter epReporter)
        : this(epReporter, Output.AnsiConsoleFactory.Create())
    {
    }

    public DaemonStartupProgressReporterAdapter(IEpDownloadProgressReporter epReporter, IAnsiConsole console)
    {
        ArgumentNullException.ThrowIfNull(epReporter);
        ArgumentNullException.ThrowIfNull(console);
        _epReporter = epReporter;
        _console = console;
    }

    public void OnSpawnStarted()
    {
        // Idempotent — multiple IPC services in the same invocation may fan
        // through the spawn path while one daemon spawn is in flight; we
        // only want one header on screen.
        if (Interlocked.Exchange(ref _bannerRendered, 1) != 0)
        {
            return;
        }
        _console.MarkupLine($"[{InfoColorMarkup}]■[/] [bold default]Starting Foundry Local server[/]");
    }

    public void OnSpawnReady(IReadOnlyList<string>? webUrls)
    {
        // Only render the closing line when this CLI invocation actually
        // showed the spawn header. Already-running daemon → silent path.
        if (Volatile.Read(ref _bannerRendered) == 0)
        {
            return;
        }
        // Idempotent: clear the flag so a second OnSpawnReady from another
        // service in the same invocation doesn't double-render.
        Interlocked.Exchange(ref _bannerRendered, 0);

        var primaryUrl = webUrls is { Count: > 0 } ? webUrls[0] : null;
        if (primaryUrl is null)
        {
            _console.MarkupLine("[#16A34A]●[/] [bold default]success:[/] [default]Server ready.[/]");
            return;
        }
        _console.MarkupLine(
            "[#16A34A]●[/] [bold default]success:[/] [default]Server ready[/] [#6B7280]({0})[/]",
            Markup.Escape(primaryUrl));
        // If the SDK reported additional URL aliases (e.g. http://localhost
        // alongside http://127.0.0.1), list them on continuation lines so the
        // user sees every reachable address without us trying to cram them
        // onto the success line.
        for (var i = 1; i < webUrls!.Count; i++)
        {
            _console.MarkupLineInterpolated($"  [#6B7280]{webUrls[i]}[/]");
        }
        Output.WebServiceUrls.RenderApiUrls(_console, webUrls);
    }

    public async Task TrackAsync(
        Func<IProgress<DaemonStartupEvent>, Task> waitForReady,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(waitForReady);

        var spawnInProgress = Volatile.Read(ref _bannerRendered) != 0;

        var events = Channel.CreateUnbounded<DaemonStartupEvent>();
        var waitTask = waitForReady(new DelegateProgress(evt => events.Writer.TryWrite(evt)));
        _ = waitTask.ContinueWith(
            completed =>
            {
                if (completed.Exception is { } ex)
                {
                    events.Writer.TryComplete(ex.InnerException ?? ex);
                }
                else
                {
                    events.Writer.TryComplete();
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        var buffered = new Queue<DaemonStartupEvent>();
        var epNames = await ReadEpNamesAsync(events.Reader, buffered, cancellationToken).ConfigureAwait(false);
        if (epNames.Length == 0)
        {
            await waitTask.ConfigureAwait(false);
            return;
        }

        // When the spawn header is on screen, ask the EP reporter to skip
        // its own "■ Setting up execution providers" header so we don't end
        // up with two consecutive ■ lines back to back. The progress bars
        // render directly under the spawn header, which reads cleanly.
        if (spawnInProgress && _epReporter is SpectreEpDownloadProgressReporter spectreEp)
        {
            spectreEp.SuppressHeaderOnce = true;
        }

        await _epReporter.TrackAsync(
            epNames,
            report => DrainEventsAsync(events.Reader, buffered, waitTask, report, cancellationToken),
            cancellationToken).ConfigureAwait(false);
        await waitTask.ConfigureAwait(false);
    }

    private static async Task<string[]> ReadEpNamesAsync(
        ChannelReader<DaemonStartupEvent> reader,
        Queue<DaemonStartupEvent> buffered,
        CancellationToken cancellationToken)
    {
        while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (reader.TryRead(out var evt))
            {
                buffered.Enqueue(evt);
                if (evt.Kind.Equals("ep-list", StringComparison.Ordinal) && evt.EpNames is { Length: > 0 })
                {
                    return evt.EpNames;
                }
            }
        }

        return [];
    }

    private static async Task DrainEventsAsync(
        ChannelReader<DaemonStartupEvent> reader,
        Queue<DaemonStartupEvent> buffered,
        Task waitTask,
        Action<string, double> report,
        CancellationToken cancellationToken)
    {
        while (buffered.TryDequeue(out var evt))
        {
            ReportEpProgress(evt, report);
        }

        while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            while (reader.TryRead(out var evt))
            {
                ReportEpProgress(evt, report);
            }
        }

        await waitTask.ConfigureAwait(false);
    }

    private static void ReportEpProgress(DaemonStartupEvent evt, Action<string, double> report)
    {
        if (evt.Kind.Equals("ep-progress", StringComparison.Ordinal)
            && evt.Percent is double percent
            && !string.IsNullOrWhiteSpace(evt.EpName))
        {
            report(evt.EpName, percent);
        }
    }

    private sealed class DelegateProgress : IProgress<DaemonStartupEvent>
    {
        private readonly Action<DaemonStartupEvent> _report;

        public DelegateProgress(Action<DaemonStartupEvent> report)
        {
            ArgumentNullException.ThrowIfNull(report);
            _report = report;
        }

        public void Report(DaemonStartupEvent value) => _report(value);
    }
}
