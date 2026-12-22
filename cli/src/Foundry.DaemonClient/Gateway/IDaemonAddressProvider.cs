// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon;

namespace Foundry.DaemonClient.Gateway;

/// <summary>
/// Provides the per-user pipe / socket address the gateway should connect to.
/// Production implementation simply delegates to
/// <c>DaemonAddress.ForCurrentUser()</c>; tests substitute a
/// scripted address so the gateway can be exercised without touching the
/// real per-user pipe namespace.
/// </summary>
public interface IDaemonAddressProvider
{
    DaemonAddress GetAddress();
}

/// <summary>
/// Production <see cref="IDaemonAddressProvider"/>. Defers to
/// <c>DaemonAddress.ForCurrentUser()</c>.
/// </summary>
internal sealed class DefaultDaemonAddressProvider : IDaemonAddressProvider
{
    public DaemonAddress GetAddress() => DaemonAddress.ForCurrentUser();
}
