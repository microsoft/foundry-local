// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Daemon.Lifecycle;

/// <summary>
/// Lifecycle state of <c>foundrylocald</c>.
/// <para>
/// Normal progression: <see cref="Bootstrap"/> → <see cref="Initializing"/> →
/// <see cref="Ready"/> → <see cref="Stopping"/>. <see cref="Failed"/> is terminal.
/// The <see cref="DaemonStateMachine"/> is the single authority gating IPC handler
/// dispatch reads it via the allowed-op matrix.
/// </para>
/// </summary>
public enum DaemonState
{
    /// <summary>Process started; IPC bind not yet attempted.</summary>
    Bootstrap,

    /// <summary>IPC bound; SDK initialization (Create + EP registration + web service start) in flight.</summary>
    Initializing,

    /// <summary>Daemon fully initialized and serving SDK ops over IPC.</summary>
    Ready,

    /// <summary>Shutdown in progress: refusing new connections, draining in-flight requests.</summary>
    Stopping,

    /// <summary>Terminal error state. The diagnostic is retained on the state machine for replay.</summary>
    Failed,
}
