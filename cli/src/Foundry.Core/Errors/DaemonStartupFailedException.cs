// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Errors;

/// <summary>
/// Thrown when the daemon transitioned to Failed state during startup
/// (SDK init, EP download, or web-service launch threw). the daemon
/// retains the originating diagnostic and replays it to late
/// <c>daemon.startup.subscribe</c> subscribers; this exception is what the
/// CLI surfaces when it observes that replay.
/// Maps to <see cref="ErrorCode.ServerError"/> (exit code 4).
/// </summary>
public sealed class DaemonStartupFailedException : FoundryException
{
    /// <summary>
    /// Daemon-supplied diagnostic blob captured at the moment of failure
    /// (typically the formatted stage name + exception type/message). Preserved
    /// verbatim so <c>foundry server logs</c> can render the same content.
    /// </summary>
    public string Diagnostic { get; }

    public DaemonStartupFailedException(string diagnostic, string? hint = null, Exception? innerException = null)
        : base(
            ErrorCode.ServerError,
            $"Daemon startup failed: {diagnostic}",
            hint ?? "Run 'foundry server logs' to see what failed, then 'foundry server stop' before retrying.",
            innerException)
    {
        Diagnostic = diagnostic;
    }
}
