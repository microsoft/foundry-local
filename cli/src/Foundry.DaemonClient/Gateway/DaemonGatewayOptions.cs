// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.DaemonClient.Gateway;

/// <summary>
/// Tunables for <see cref="DaemonGateway"/>. Defaults match; tests
/// shrink them aggressively so timeout/retry behaviour is exercisable in
/// milliseconds rather than minutes.
/// </summary>
public sealed class DaemonGatewayOptions
{
    /// <summary>
    /// Total time the gateway will wait for IPC to come up after spawning the
    /// daemon. 15 seconds matches the documented default.
    /// </summary>
    public TimeSpan IpcConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Total time <c>server stop</c> waits for the discovered daemon process
    /// to disappear after graceful shutdown is requested.
    /// </summary>
    public TimeSpan DaemonShutdownTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Initial back-off between try-connect attempts during the post-spawn
    /// poll loop. Exponential growth, capped by
    /// <see cref="MaxConnectPollInterval"/>.
    /// </summary>
    public TimeSpan InitialConnectPollInterval { get; init; } = TimeSpan.FromMilliseconds(50);

    /// <summary>Cap on the post-spawn try-connect back-off.</summary>
    public TimeSpan MaxConnectPollInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Maximum time allowed without a heartbeat / progress event during
    /// startup before the gateway gives up. 3 minutes is the
    /// documented default; shrink in tests.
    /// </summary>
    public TimeSpan StartupInactivityTimeout { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>
    /// Time the CLI waits to acquire the per-user spawn lock before assuming
    /// it will never get it. this should be larger than
    /// <see cref="IpcConnectTimeout"/> so the second-arriver waits for the
    /// first-arriver's spawn to finish.
    /// </summary>
    public TimeSpan SpawnLockTimeout { get; init; } = TimeSpan.FromSeconds(30);
}
