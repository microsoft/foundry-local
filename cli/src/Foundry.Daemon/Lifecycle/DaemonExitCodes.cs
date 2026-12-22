// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Daemon.Lifecycle;

/// <summary>
/// Process exit codes for <c>foundrylocald</c>. Stable values — the spawning
/// CLI (<c>DaemonGateway</c>) keys retry behaviour on
/// these.
/// </summary>
/// <remarks>
/// Values follow the BSD <c>sysexits.h</c> convention where it makes sense
/// (e.g. <see cref="AlreadyRunning"/> = 75 = <c>EX_TEMPFAIL</c> — the spawning
/// CLI should retry try-connect immediately rather than treating it as a fatal
/// error). Non-sysexits values are picked to avoid colliding with shell-reserved
/// codes (1, 2, 126–165, 255).
/// </remarks>
internal static class DaemonExitCodes
{
    /// <summary>Successful exit (clean shutdown).</summary>
    public const int Success = 0;

    /// <summary>Generic startup failure (any post-bind step failed). The
    /// <c>StartupFailure</c> diagnostic is in <c>~/.foundry/logs/</c>.</summary>
    public const int StartupFailed = 70;

    /// <summary>
    /// IPC bind contention: another <c>foundrylocald</c> already
    /// owns the per-user pipe/socket. The spawning CLI should immediately
    /// retry try-connect rather than re-spawn.
    /// <para>Value <c>75</c> is BSD <c>EX_TEMPFAIL</c> — the canonical
    /// "transient failure, please retry" exit code.</para>
    /// </summary>
    public const int AlreadyRunning = 75;
}
