// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Errors;

/// <summary>
/// Thrown by the IPC client when the daemon's reported <c>protocol_version</c>
/// does not match the CLI's compiled-in version. Hard fail — there is
/// no compatibility window between protocol versions.
/// Maps to <see cref="ErrorCode.ServerError"/> (exit code 4).
/// </summary>
/// <remarks>
/// App-version mismatch (CLI vs daemon at the same protocol version) is a
/// soft warning, not this exception.
/// </remarks>
public sealed class DaemonProtocolVersionMismatchException : FoundryException
{
    /// <summary>The protocol version baked into the CLI build.</summary>
    public int ExpectedVersion { get; }

    /// <summary>The protocol version reported by the daemon during handshake.</summary>
    public int ActualVersion { get; }

    public DaemonProtocolVersionMismatchException(
        int expectedVersion,
        int actualVersion,
        string? hint = null,
        Exception? innerException = null)
        : base(
            ErrorCode.ServerError,
            $"Daemon protocol version mismatch: CLI expected {expectedVersion}, daemon reported {actualVersion}.",
            hint ?? "Run 'foundry server stop' to terminate the old daemon; the next command will start a matching one.",
            innerException)
    {
        ExpectedVersion = expectedVersion;
        ActualVersion = actualVersion;
    }
}
