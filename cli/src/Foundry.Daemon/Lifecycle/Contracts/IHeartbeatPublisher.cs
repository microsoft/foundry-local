// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

/// <summary>
/// Lifecycle abstraction for daemon startup heartbeats.
/// </summary>

namespace Foundry.Daemon.Lifecycle.Contracts;

/// <summary>
/// Periodic heartbeat publisher (~5s cadence) used during the
/// Initializing window so connected CLI subscribers can detect a hung daemon.
/// Stopped by <c>DaemonStartup</c> once the Ready transition completes.
/// </summary>
internal interface IHeartbeatPublisher
{
    /// <summary>Begins publishing heartbeats at <paramref name="cadence"/>. Idempotent.</summary>
    void Start(TimeSpan cadence);

    /// <summary>Stops publishing and waits for the in-flight tick to flush. Idempotent.</summary>
    Task StopAsync();
}
