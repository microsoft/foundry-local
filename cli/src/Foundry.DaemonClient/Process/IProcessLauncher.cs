// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.DaemonClient.Process;

/// <summary>
/// Test seam for spawning the <c>foundrylocald</c> daemon. Production wiring
/// uses <see cref="SystemProcessLauncher"/>; tests substitute a no-op or
/// recording double so the gateway's spawn flow can be exercised without
/// actually starting a process.
/// </summary>
/// <remarks>
/// Detached spawn semantics are owned by the implementation —
/// callers see only "give me a process id back". Tear-down is the daemon's
/// responsibility (idle timeout, <c>server stop</c>); the launcher does not
/// retain a handle.
/// </remarks>
public interface IProcessLauncher
{
    /// <summary>
    /// Spawns <paramref name="executablePath"/> detached from the current
    /// process. Returns the OS process id when the spawn succeeded.
    /// </summary>
    /// <param name="executablePath">Absolute path to the daemon binary.</param>
    /// <param name="arguments">Command-line arguments (e.g. <c>--foreground</c>).</param>
    /// <param name="ct">Cancellation token (only honoured up to spawn).</param>
    /// <exception cref="Foundry.Core.Errors.DaemonUnreachableException">
    /// Thrown when the executable is missing (corrupt install) or the OS
    /// refuses to spawn it. The hint guides the user to reinstall.
    /// </exception>
    int Launch(string executablePath, IReadOnlyList<string> arguments, CancellationToken ct);
}
