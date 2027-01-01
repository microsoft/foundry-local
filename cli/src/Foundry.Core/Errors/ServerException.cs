// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Errors;

/// <summary>
/// Foundry daemon/server returned an error or is unreachable. Exit code 4.
/// </summary>
public sealed class ServerException : FoundryException
{
    public bool IsDaemonHealthFailure { get; }

    public ServerException(
        string message,
        string? hint = null,
        Exception? innerException = null,
        bool isDaemonHealthFailure = false)
        : base(
            ErrorCode.ServerError,
            message,
            hint ?? "Try 'foundry server stop' then 'foundry server start'.",
            innerException)
    {
        IsDaemonHealthFailure = isDaemonHealthFailure;
    }
}
