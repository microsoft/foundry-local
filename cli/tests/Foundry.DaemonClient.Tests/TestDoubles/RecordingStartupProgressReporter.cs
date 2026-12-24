// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.DaemonClient.Progress;

namespace Foundry.DaemonClient.Tests.TestDoubles;

/// <summary>
/// Recording <see cref="IDaemonStartupProgressReporter"/> for asserting which
/// spawn affordances are invoked (banner / Server-ready line) and in what
/// order. <see cref="TrackAsync"/> still drives the supplied
/// <c>waitForReady</c> delegate so callers see real EnsureReady behavior.
/// </summary>
internal sealed class RecordingStartupProgressReporter : IDaemonStartupProgressReporter
{
    public int SpawnStartedCount { get; private set; }
    public List<IReadOnlyList<string>?> SpawnReadyCalls { get; } = new();
    public int TrackCount { get; private set; }

    public Task TrackAsync(
        Func<IProgress<DaemonStartupEvent>, Task> waitForReady,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(waitForReady);
        TrackCount++;
        return waitForReady(new NullProgress());
    }

    public void OnSpawnStarted() => SpawnStartedCount++;

    public void OnSpawnReady(IReadOnlyList<string>? webUrls) => SpawnReadyCalls.Add(webUrls);

    private sealed class NullProgress : IProgress<DaemonStartupEvent>
    {
        public void Report(DaemonStartupEvent value) { }
    }
}
