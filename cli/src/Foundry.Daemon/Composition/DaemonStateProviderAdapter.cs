// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc;
using Foundry.Daemon.Lifecycle;
using CoreState = Foundry.Core.Errors.DaemonState;

namespace Foundry.Daemon.Composition;

/// <summary>
/// Adapts the daemon-internal <see cref="DaemonStateMachine"/> to the
/// <see cref="IDaemonStateProvider"/> contract the dispatcher consumes.
/// Read-only — transitions remain owned by <c>DaemonStartup</c> /
/// <c>DaemonShutdown</c>, which hold the state machine directly.
/// </summary>
internal sealed class DaemonStateProviderAdapter : IDaemonStateProvider
{
    private readonly DaemonStateMachine _machine;

    public DaemonStateProviderAdapter(DaemonStateMachine machine)
    {
        ArgumentNullException.ThrowIfNull(machine);
        _machine = machine;
    }

    public CoreState CurrentState => DaemonStateMap.ToWire(_machine.Current);

    public string? StartupFailureDiagnostic => _machine.FailureDiagnostic?.ToString();
}
