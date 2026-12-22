// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;

namespace Foundry.Core.Daemon.Ipc;

/// <summary>
/// Read-only view onto the daemon's lifecycle state for the IPC dispatcher
/// The daemon state machine implements this;
/// the dispatcher and its tests depend only on this interface.
/// </summary>
/// <remarks>
/// <para>
/// Kept tight on purpose — the dispatcher only needs to know the current
/// state and the recorded startup diagnostic (replayed to late
/// <c>daemon.startup.subscribe</c> subscribers / the Failed-state
/// row of the allowed-op matrix). Everything else (transitions, heartbeat
/// publishing, etc.) lives behind the implementing type.
/// </para>
/// <para>
/// Lives in <c>Foundry.Core.Daemon.Ipc</c> — not <c>Foundry.Daemon</c> —
/// because both the daemon-side dispatcher and the unit-test stub need to
/// reference it; that places it on the contract surface, not the
/// implementation surface.
/// </para>
/// </remarks>
public interface IDaemonStateProvider
{
    /// <summary>The daemon's current lifecycle state.</summary>
    DaemonState CurrentState { get; }

    /// <summary>
    /// When <see cref="CurrentState"/> is <see cref="DaemonState.Failed"/>,
    /// the recorded startup-failure diagnostic that should be replayed to
    /// late subscribers. Otherwise <c>null</c>.
    /// </summary>
    string? StartupFailureDiagnostic { get; }
}
