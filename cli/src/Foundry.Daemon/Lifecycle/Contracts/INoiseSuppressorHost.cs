// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

/// <summary>
/// Lifecycle abstraction for SDK noise suppression.
/// </summary>

namespace Foundry.Daemon.Lifecycle.Contracts;

/// <summary>
/// Activates noise suppression around SDK init (site
/// of activation moves from CLI into <c>DaemonStartup</c>). The returned
/// <see cref="IDisposable"/> restores stdout/stderr handles when disposed.
/// </summary>
internal interface INoiseSuppressorHost
{
    IDisposable Activate();
}
