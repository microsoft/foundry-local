// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Errors;

/// <summary>
/// Thrown when the CLI cannot reach the daemon at all — pipe/socket connect
/// failed, daemon process not running, or transport died mid-request.
/// Maps to <see cref="ErrorCode.ServerError"/> (exit code 4).
/// </summary>
/// <remarks>
/// Distinct from <see cref="DaemonNotReadyException"/> (daemon is up but in
/// Bootstrap/Initializing) and <see cref="DaemonShuttingDownException"/>
/// (daemon is up but in Stopping). This exception means "I tried to connect
/// and there is no daemon to talk to."
/// </remarks>
public sealed class DaemonUnreachableException : FoundryException
{
    public DaemonUnreachableException(string message, string? hint = null, Exception? innerException = null)
        : base(
            ErrorCode.ServerError,
            message,
            hint ?? "Run 'foundry server status' to inspect, or 'foundry server logs' for details.",
            innerException)
    {
    }
}
