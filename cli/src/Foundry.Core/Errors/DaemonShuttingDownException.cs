// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Errors;

/// <summary>
/// Thrown when an IPC operation arrives while the daemon is in Stopping state.
/// only <c>daemon.shutdown</c> (idempotent) is accepted in this
/// state; everything else is rejected with this exception.
/// Maps to <see cref="ErrorCode.ServerError"/> (exit code 4).
/// </summary>
public sealed class DaemonShuttingDownException : FoundryException
{
    public DaemonShuttingDownException(string? hint = null, Exception? innerException = null)
        : base(
            ErrorCode.ServerError,
            "The daemon is shutting down and is not accepting new requests.",
            hint ?? "Wait for shutdown to complete, then run the command again.",
            innerException)
    {
    }
}
