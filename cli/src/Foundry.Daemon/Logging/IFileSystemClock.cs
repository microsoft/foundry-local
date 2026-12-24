// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Daemon.Logging;

/// <summary>
/// Test seam over <see cref="DateTimeOffset.UtcNow"/>. Used by
/// <see cref="DaemonFileLoggerProvider"/> to decide when to roll the log file
/// and by <c>IdleTimeoutMonitor</c> to compute idle elapsed time. Centralised
/// here so any time-sensitive daemon component shares one clock abstraction.
/// </summary>
internal interface IFileSystemClock
{
    DateTimeOffset UtcNow { get; }
}
