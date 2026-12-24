// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Platform;
using Foundry.Core.Sdk;
using Spectre.Console;

namespace Foundry.Cli.Sdk;

/// <summary>
/// Spectre.Console-backed <see cref="IModelDownloadProgressReporter"/> that
/// renders a single-row progress widget for a model download with size,
/// transfer-rate and ETA columns.
/// </summary>
/// <remarks>
/// <para>
/// Mirrors the visual language of <see cref="SpectreEpDownloadProgressReporter"/>
/// (header note + Spectre <see cref="Progress"/> widget that stays on screen
/// after completion) so first-run EP setup and per-model downloads share a
/// consistent UX.
/// </para>
/// <para>
/// While the SDK download runs, native stdio is silenced via
/// <see cref="NoiseSuppressionLayers.NativeOnly"/> so ORT/cpuinfo warnings
/// can't shred the live progress bar. The managed <see cref="Console"/>
/// writers are intentionally left alone — Spectre's writer captured at
/// startup keeps painting through them.
/// </para>
/// <para>
/// Spectre auto-downgrades the live widget to plain status lines on
/// non-interactive consoles (CI logs, piped stdout), so we don't need to
/// detect that ourselves.
/// </para>
/// </remarks>
internal sealed class SpectreModelDownloadProgressReporter : IModelDownloadProgressReporter
{
    private const double UnknownSizeMaxValue = 100d;

    private readonly IAnsiConsole _console;
    private readonly INoiseSuppressor _noiseSuppressor;

    public SpectreModelDownloadProgressReporter(INoiseSuppressor noiseSuppressor)
        : this(Output.AnsiConsoleFactory.Create(), noiseSuppressor)
    {
    }

    public SpectreModelDownloadProgressReporter(IAnsiConsole console, INoiseSuppressor noiseSuppressor)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(noiseSuppressor);
        _console = console;
        _noiseSuppressor = noiseSuppressor;
    }

    public async Task TrackAsync(
        string label,
        long? totalBytes,
        Func<IProgress<double>, Task> download,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(download);

        // Header — status-line palette (info glyph blue
        // #2563EB, label bold default-fg, body dim grey).
        var sizeSuffix = totalBytes is > 0
            ? $", {Markup.Escape(FormatBytes(totalBytes!.Value))}"
            : string.Empty;
        _console.Markup("[#2563EB]■[/] [bold default]Downloading model[/] ");
        _console.MarkupLine("[#6B7280]({0}{1})[/]", Markup.Escape(label), sizeSuffix);

        var hasSize = totalBytes is > 0;
        var maxValue = hasSize ? (double)totalBytes!.Value : UnknownSizeMaxValue;

        await _console.Progress()
            .AutoClear(false)
            .HideCompleted(false)
            .Columns(BuildColumns(hasSize))
            .StartAsync(async ctx =>
            {
                var task = ctx.AddTask(Markup.Escape(label), maxValue: maxValue);

                var reporter = new PercentProgress(task, maxValue);

                // Native-only suppression: silences ORT/cpuinfo writes that
                // would otherwise corrupt the bar, but leaves managed
                // Console.Out alone so Spectre keeps painting.
                using var scope = _noiseSuppressor.SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly);
                await download(reporter).ConfigureAwait(false);

                if (!task.IsFinished)
                {
                    task.Value = maxValue;
                }
            }).ConfigureAwait(false);
    }

    /// <summary>
    /// Column composition shared with <see cref="SpectreEpDownloadProgressReporter"/>:
    /// muted-yellow bar + spinner while running, green when finished
    /// (success palette). Byte-aware columns
    /// (Downloaded / Speed / ETA) only render when the total size is known;
    /// otherwise we fall back to a percentage-only display so they don't
    /// show nonsense.
    /// </summary>
    internal static ProgressColumn[] BuildColumns(bool hasSize)
    {
        // Pastel yellow (#FFEE8C) — soft "in progress" cue that reads as
        // not-yet-done without competing with the rest of the output.
        // Flips to success green (#16A34A) once the bar fills so users get
        // a clear "done" cue at a glance.
        var inProgress = new Style(foreground: new Color(0xFF, 0xEE, 0x8C));
        var success = new Style(foreground: new Color(0x16, 0xA3, 0x4A));
        var muted = new Style(foreground: new Color(0x9C, 0xA3, 0xAF));

        var description = new TaskDescriptionColumn { Alignment = Justify.Left };
        var bar = new ProgressBarColumn
        {
            CompletedStyle = inProgress,
            FinishedStyle = success,
            RemainingStyle = new Style(foreground: new Color(0x37, 0x41, 0x51)),
        };
        var percent = new PercentageColumn
        {
            Style = muted,
            CompletedStyle = success,
        };
        // Spinner shares the in-progress yellow so the "still working"
        // affordance reads as a single unit with the bar.
        var spinner = new SpinnerColumn(Spinner.Known.Dots) { Style = inProgress };

        if (!hasSize)
        {
            return new ProgressColumn[] { description, bar, percent, spinner };
        }

        return new ProgressColumn[]
        {
            description,
            bar,
            percent,
            new DownloadedColumn(),
            new TransferSpeedColumn(),
            new RemainingTimeColumn(),
            spinner,
        };
    }

    /// <summary>Compact byte formatter for the status-line header.</summary>
    private static string FormatBytes(long bytes)
    {
        const double KB = 1024d;
        const double MB = KB * 1024d;
        const double GB = MB * 1024d;
        return bytes switch
        {
            >= (long)GB => FormattableString.Invariant($"{bytes / GB:0.0} GB"),
            >= (long)MB => FormattableString.Invariant($"{bytes / MB:0.0} MB"),
            >= (long)KB => FormattableString.Invariant($"{bytes / KB:0.0} KB"),
            _ => FormattableString.Invariant($"{bytes} B"),
        };
    }

    /// <summary>Translates SDK percentage progress (0..100) into Spectre's
    /// task value (which is byte-counted when total size is known, percent
    /// otherwise). Ignores NaN and clamps out-of-range reports so a
    /// misbehaving SDK can't crash the widget.</summary>
    private sealed class PercentProgress : IProgress<double>
    {
        private readonly ProgressTask _task;
        private readonly double _maxValue;

        public PercentProgress(ProgressTask task, double maxValue)
        {
            _task = task;
            _maxValue = maxValue;
        }

        public void Report(double value)
        {
            if (double.IsNaN(value))
            {
                return;
            }
            var clamped = Math.Clamp(value, 0d, 100d);
            _task.Value = (clamped / 100d) * _maxValue;
        }
    }
}
