// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

/// <summary>
/// Raised when another daemon already owns the per-user IPC endpoint.
/// </summary>

namespace Foundry.Daemon.Lifecycle.Contracts;

/// <summary>
/// Thrown by <see cref="IIpcServerHost.BindAsync"/> when another daemon
/// process already owns the per-user pipe/UDS address. Translated
/// by <c>DaemonStartup</c> into <see cref="DaemonExitCodes.AlreadyRunning"/>.
/// </summary>
internal sealed class DaemonBindContentionException : Exception
{
    public DaemonBindContentionException()
        : base("Another foundrylocald instance already owns the per-user IPC address.") { }

    public DaemonBindContentionException(string message) : base(message) { }

    public DaemonBindContentionException(string message, Exception inner) : base(message, inner) { }
}
