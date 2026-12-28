// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc.Contracts;

namespace Foundry.DaemonClient.Progress;

internal sealed class NullDaemonStartupProgressReporter : IDaemonStartupProgressReporter
{
    public Task TrackAsync(
        Func<IProgress<DaemonStartupEvent>, Task> waitForReady,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(waitForReady);
        return waitForReady(new NullProgress());
    }

    private sealed class NullProgress : IProgress<DaemonStartupEvent>
    {
        public void Report(DaemonStartupEvent value) { }
    }
}
