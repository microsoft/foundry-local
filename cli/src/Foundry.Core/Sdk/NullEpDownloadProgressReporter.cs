// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk;

/// <summary>
/// Default <see cref="IEpDownloadProgressReporter"/> that drops progress events
/// on the floor. Used by JSON mode (where intermediate progress would corrupt
/// the response envelope) and tests.
/// </summary>
public sealed class NullEpDownloadProgressReporter : IEpDownloadProgressReporter
{
    public Task TrackAsync(
        IReadOnlyList<string> epNames,
        Func<Action<string, double>, Task> download,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(download);
        return download(static (_, _) => { });
    }
}
