// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk;

/// <summary>
/// Default <see cref="IModelDownloadProgressReporter"/> that drops progress
/// events on the floor. Used by JSON mode (where intermediate progress would
/// corrupt the response envelope) and tests.
/// </summary>
public sealed class NullModelDownloadProgressReporter : IModelDownloadProgressReporter
{
    /// <summary>No-op progress sink that avoids the <see cref="SynchronizationContext"/>
    /// capture overhead of <see cref="Progress{T}"/>.</summary>
    private sealed class NoOpProgress : IProgress<double>
    {
        public static readonly NoOpProgress Instance = new();
        public void Report(double value) { }
    }

    public Task TrackAsync(
        string label,
        long? totalBytes,
        Func<IProgress<double>, Task> download,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(download);
        return download(NoOpProgress.Instance);
    }
}
