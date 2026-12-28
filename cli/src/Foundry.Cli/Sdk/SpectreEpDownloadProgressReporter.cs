// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Output;
using Foundry.Core.Platform;
using Foundry.Core.Sdk;
using Spectre.Console;

namespace Foundry.Cli.Sdk;

/// <summary>
/// Spectre.Console-backed <see cref="IEpDownloadProgressReporter"/> that draws
/// one progress row per execution provider during download and registration.
/// </summary>
/// <remarks>
/// <para>
/// Renders a header note (<c>note: Setting up execution providers (N)</c>)
/// followed by a multi-row Spectre <see cref="Progress"/> widget — one row
/// per EP with description, bar, percentage and a spinner. The widget is kept
/// on screen after completion so the user can see what was set up before the
/// command's own output appears.
/// </para>
/// <para>
/// While the SDK download runs, native stdio is silenced via
/// <see cref="NoiseSuppressionLayers.NativeOnly"/> so ORT/cpuinfo warnings
/// can't shred the live progress bars. The managed <see cref="Console"/>
/// writers are intentionally <em>not</em> redirected — Spectre's writer was
/// captured at startup and points at the original stdout
/// <c>SafeFileHandle</c>, which survives the native fd / std-handle swap, so
/// the bars keep rendering uninterrupted.
/// </para>
/// <para>
/// Spectre auto-downgrades the live widget to plain status lines on
/// non-interactive consoles (CI logs, piped stdout), so we don't need to
/// detect that ourselves.
/// </para>
/// </remarks>
internal sealed class SpectreEpDownloadProgressReporter : IEpDownloadProgressReporter
{
    private readonly IAnsiConsole _console;
    private readonly INoiseSuppressor _noiseSuppressor;

    public SpectreEpDownloadProgressReporter(INoiseSuppressor noiseSuppressor)
        : this(Output.AnsiConsoleFactory.Create(), noiseSuppressor)
    {
    }

    public SpectreEpDownloadProgressReporter(IAnsiConsole console, INoiseSuppressor noiseSuppressor)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(noiseSuppressor);
        _console = console;
        _noiseSuppressor = noiseSuppressor;
    }

    /// <summary>
    /// When set to <c>true</c>, the next call to <see cref="TrackAsync"/> skips
    /// the "■ Setting up execution providers (N to prepare)" header. Used by
    /// <see cref="DaemonStartupProgressReporterAdapter"/> when it has already
    /// rendered its own "■ Starting Foundry server" header for the spawn —
    /// avoids two consecutive ■ lines that confuse the eye.
    /// </summary>
    /// <remarks>
    /// Stateful by design. The adapter sets it before invoking
    /// <see cref="TrackAsync"/> and the reporter clears it on entry, so the
    /// suppression is one-shot and can't accidentally bleed into a later
    /// EP-download cycle within the same CLI invocation.
    /// </remarks>
    internal bool SuppressHeaderOnce { get; set; }

    public async Task TrackAsync(
        IReadOnlyList<string> epNames,
        Func<Action<string, double>, Task> download,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(epNames);
        ArgumentNullException.ThrowIfNull(download);

        var renderHeader = !SuppressHeaderOnce;
        SuppressHeaderOnce = false;

        if (epNames.Count == 0)
        {
            // Even with no rows to render we still want the noise gone.
            using var emptyScope = _noiseSuppressor.SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly);
            await download(static (_, _) => { }).ConfigureAwait(false);
            return;
        }

        if (renderHeader)
        {
            // Header — status-line palette (info glyph blue
            // #2563EB, label bold default-fg, body dim grey). Matches
            // SpectreModelDownloadProgressReporter so first-run setup and
            // per-model downloads share a look.
            var plural = epNames.Count == 1 ? "execution provider" : "execution providers";
            _console.Markup("[#2563EB]■[/] [bold default]Setting up {0}[/] ", plural);
            _console.MarkupLine("[#6B7280]({0} to prepare)[/]", epNames.Count);
        }

        await _console.Progress()
            .AutoClear(false)
            .HideCompleted(false)
            .Columns(SpectreModelDownloadProgressReporter.BuildColumns(hasSize: false))
            .StartAsync(async ctx =>
            {
                var tasks = new Dictionary<string, ProgressTask>(StringComparer.Ordinal);
                foreach (var name in epNames)
                {
                    tasks[name] = ctx.AddTask(Markup.Escape(name), maxValue: 100d);
                }

                void Report(string name, double percent)
                {
                    if (tasks.TryGetValue(name, out var task))
                    {
                        task.Value = Math.Clamp(percent, 0d, 100d);
                    }
                }

                // Native-only suppression: silences ORT/cpuinfo writes that
                // would otherwise corrupt the bars, but leaves managed
                // Console.Out alone so Spectre keeps painting.
                using var scope = _noiseSuppressor.SuppressNativeOutput(NoiseSuppressionLayers.NativeOnly);
                await download(Report).ConfigureAwait(false);

                // The SDK can complete without firing a final 100% callback for
                // every EP — finish any open bars so the widget exits cleanly.
                foreach (var task in tasks.Values)
                {
                    if (!task.IsFinished)
                    {
                        task.Value = 100d;
                    }
                }
            }).ConfigureAwait(false);
    }
}
