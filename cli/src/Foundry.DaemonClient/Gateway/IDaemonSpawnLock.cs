// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon;

namespace Foundry.DaemonClient.Gateway;

/// <summary>
/// Cross-process exclusive lock on the CLI-side spawn. Held by the
/// gateway from before <c>Process.Start("foundrylocald")</c> until bootstrap
/// IPC connects (or spawn fails). The daemon never acquires this lock — the
/// IPC server bind is the daemon-singleton guard.
/// </summary>
/// <remarks>
/// Wraps static <see cref="DaemonLockFile"/> operations behind an interface
/// so unit tests can simulate contention / abandonment without touching the
/// real filesystem.
/// </remarks>
public interface IDaemonSpawnLock
{
    /// <summary>
    /// Attempts to acquire the lock within <paramref name="timeout"/>. The
    /// returned disposable releases the lock on dispose; <c>null</c> means
    /// the timeout expired.
    /// </summary>
    Task<IDisposable?> TryAcquireAsync(TimeSpan timeout, CancellationToken cancellationToken);
}

/// <summary>
/// Production <see cref="IDaemonSpawnLock"/> backed by the static
/// <see cref="DaemonLockFile"/>. Holds no state — every acquisition delegates
/// to <see cref="DaemonLockFile.TryAcquireAsync(TimeSpan, CancellationToken)"/>
/// which uses the well-known per-user lock file path.
/// </summary>
internal sealed class DaemonSpawnLock : IDaemonSpawnLock
{
    public async Task<IDisposable?> TryAcquireAsync(TimeSpan timeout, CancellationToken cancellationToken)
    {
        var handle = await DaemonLockFile.TryAcquireAsync(timeout, cancellationToken).ConfigureAwait(false);
        return handle;
    }
}
