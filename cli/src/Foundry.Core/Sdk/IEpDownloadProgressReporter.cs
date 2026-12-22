// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk;

/// <summary>
/// Surfaces progress for the SDK's execution-provider (EP) download/registration
/// step that runs during Foundry Local SDK initialisation.
/// </summary>
/// <remarks>
/// <para>
/// EPs (e.g. <c>WebGpuExecutionProvider</c>) are
/// downloaded on first use; the operation can take seconds to minutes on a
/// cold cache. Without surfacing that work the CLI appears to hang.
/// </para>
/// <para>
/// Implementations are expected to render some form of multi-task progress
/// (one row per EP) and remain visible after completion so the user knows what
/// just happened. JSON / non-interactive sinks are free to no-op.
/// </para>
/// </remarks>
public interface IEpDownloadProgressReporter
{
    /// <summary>
    /// Drives the supplied <paramref name="download"/> while reporting per-EP
    /// progress. The callback handed to <paramref name="download"/> matches the
    /// SDK's <c>Action&lt;string, double&gt;</c> shape: <c>(epName, percent)</c>
    /// where <c>percent</c> is in [0, 100].
    /// </summary>
    Task TrackAsync(
        IReadOnlyList<string> epNames,
        Func<Action<string, double>, Task> download,
        CancellationToken cancellationToken = default);
}
