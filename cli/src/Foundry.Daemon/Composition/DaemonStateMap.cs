// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using CoreState = Foundry.Core.Errors.DaemonState;
using LifecycleState = Foundry.Daemon.Lifecycle.DaemonState;

namespace Foundry.Daemon.Composition;

/// <summary>
/// Reusable two-way mapping between the daemon-internal lifecycle enum
/// (<see cref="LifecycleState"/>) and the wire/Core enum
/// (<see cref="CoreState"/>). Both enums share the same names and ordering;
/// this conversion is total. Centralising it here means the dispatcher,
/// status handler, startup-subscribe handler, and tests cannot drift.
/// </summary>
internal static class DaemonStateMap
{
    public static CoreState ToWire(LifecycleState s) => s switch
    {
        LifecycleState.Bootstrap => CoreState.Bootstrap,
        LifecycleState.Initializing => CoreState.Initializing,
        LifecycleState.Ready => CoreState.Ready,
        LifecycleState.Stopping => CoreState.Stopping,
        LifecycleState.Failed => CoreState.Failed,
        _ => throw new ArgumentOutOfRangeException(nameof(s), s, "Unknown lifecycle DaemonState."),
    };
}
