// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;

namespace Foundry.Core.Sdk.Dtos;

/// <summary>Snapshot of the local Foundry web service.</summary>
public sealed class ServerStatus
{
    /// <summary>
    /// Daemon lifecycle state, or <see langword="null"/> when no daemon
    /// process is running at all (try-connect fails). Surfaces the full
    /// Bootstrap/Initializing/Ready/Stopping/Failed enum so callers can
    /// distinguish "starting up" from "already running" from "crashed".
    /// </summary>
    public DaemonState? State { get; init; }

    /// <summary>
    /// True when the daemon is in <see cref="DaemonState.Ready"/>. Convenience
    /// shortcut equivalent to <c>State == DaemonState.Ready</c>.
    /// </summary>
    public bool Running { get; init; }

    /// <summary>
    /// SDK web-service URLs reported by the daemon. Empty unless
    /// <see cref="State"/> is <see cref="DaemonState.Ready"/>.
    /// </summary>
    public IReadOnlyList<string> Urls { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Diagnostic message recorded for a Failed-state daemon, otherwise
    /// <see langword="null"/>.
    /// </summary>
    public string? Diagnostic { get; init; }
}
