// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk;

/// <summary>
/// Surfaces progress for a single model (or variant) download. Sibling of
/// <see cref="IEpDownloadProgressReporter"/>: implementations render some
/// form of live progress UI; JSON / non-interactive sinks are free to no-op
/// so intermediate updates don't corrupt structured output.
/// </summary>
/// <remarks>
/// <para>
/// The SDK's <c>IModel.DownloadAsync</c> reports progress as a percentage in
/// [0, 100]. Implementations multiply by <paramref name="totalBytes"/>/100
/// when it is known so they can drive byte-aware Spectre columns
/// (<c>DownloadedColumn</c>, <c>TransferSpeedColumn</c>, <c>RemainingTimeColumn</c>);
/// when the total is unknown they fall back to a percentage-only display.
/// </para>
/// </remarks>
public interface IModelDownloadProgressReporter
{
    /// <summary>
    /// Drives <paramref name="download"/> while reporting per-model progress
    /// to the user. <paramref name="download"/> must invoke the supplied
    /// <see cref="IProgress{Double}"/> with values in [0, 100] (percent).
    /// </summary>
    /// <param name="label">Stable label for the row (model alias or variant id).</param>
    /// <param name="totalBytes">Total download size in bytes when known; <c>null</c> otherwise.</param>
    /// <param name="download">Async work that performs the download.</param>
    Task TrackAsync(
        string label,
        long? totalBytes,
        Func<IProgress<double>, Task> download,
        CancellationToken cancellationToken = default);
}
