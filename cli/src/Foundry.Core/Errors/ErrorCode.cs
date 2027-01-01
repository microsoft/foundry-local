// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Errors;

/// <summary>
/// Stable, machine-readable category for every <see cref="FoundryException"/>.
/// Each code maps to a process exit code and to a wire string
/// (UPPER_SNAKE_CASE) used in JSON error output.
/// </summary>
/// <remarks>
/// Numeric ordering is irrelevant — values are exposed via name and wire-string
/// only and may be reordered without breaking callers. Never reuse a name once
/// published.
/// </remarks>
public enum ErrorCode
{
    /// <summary>Unclassified failure. Exit code 1.</summary>
    InternalError,

    /// <summary>Argument parse error / invalid flag value. Exit code 2.</summary>
    InvalidArgument,

    /// <summary>Unknown top-level or subcommand. Exit code 2.</summary>
    UnknownCommand,

    /// <summary>Model alias did not match any catalog entry. Exit code 3.</summary>
    ModelNotFound,

    /// <summary>Daemon/server returned 5xx, crashed, or is unreachable. Exit code 4.</summary>
    ServerError,

    /// <summary>Generic network failure (no internet, DNS, socket). Exit code 5.</summary>
    NetworkError,

    /// <summary>SSL/TLS negotiation failed (cert, proxy, VPN). Exit code 5.</summary>
    SslError,

    /// <summary>Permission denied accessing files/sockets/devices. Exit code 6.</summary>
    PermissionError,

    /// <summary>I/O failure that is not a permission error. Exit code 6.</summary>
    FileIoError,

    /// <summary>Insufficient memory to load a model. Exit code 1.</summary>
    OutOfMemory,

    /// <summary>Output-token limit reached without visible assistant output. Exit code 7.</summary>
    GenerationLimit,

    /// <summary>User cancelled (Ctrl+C / cancellation token). Exit code 130 — render nothing.</summary>
    Cancelled,
}

/// <summary>
/// Helpers for <see cref="ErrorCode"/>. Implemented as a non-allocating
/// switch expression so it stays AOT- and trim-clean (no reflection over enum names).
/// </summary>
public static class ErrorCodes
{
    /// <summary>
    /// Default exit code for a given <see cref="ErrorCode"/>.
    /// </summary>
    public static int ToExitCode(this ErrorCode code) => code switch
    {
        ErrorCode.InternalError => 1,
        ErrorCode.InvalidArgument => 2,
        ErrorCode.UnknownCommand => 2,
        ErrorCode.ModelNotFound => 3,
        ErrorCode.ServerError => 4,
        ErrorCode.NetworkError => 5,
        ErrorCode.SslError => 5,
        ErrorCode.PermissionError => 6,
        ErrorCode.FileIoError => 6,
        ErrorCode.OutOfMemory => 1,
        ErrorCode.GenerationLimit => 7,
        ErrorCode.Cancelled => 130,
        _ => throw new ArgumentOutOfRangeException(
            nameof(code),
            code,
            "ErrorCode is missing an exit-code mapping. Update ErrorCodes.ToExitCode."),
    };

    /// <summary>
    /// Stable wire string for JSON output. UPPER_SNAKE_CASE.
    /// Hand-mapped (not <c>nameof</c>+casing) so the wire contract is reviewable
    /// in one place and survives accidental enum renames.
    /// </summary>
    public static string ToWireString(this ErrorCode code) => code switch
    {
        ErrorCode.InternalError => "INTERNAL_ERROR",
        ErrorCode.InvalidArgument => "INVALID_ARGUMENT",
        ErrorCode.UnknownCommand => "UNKNOWN_COMMAND",
        ErrorCode.ModelNotFound => "MODEL_NOT_FOUND",
        ErrorCode.ServerError => "SERVER_ERROR",
        ErrorCode.NetworkError => "NETWORK_ERROR",
        ErrorCode.SslError => "SSL_ERROR",
        ErrorCode.PermissionError => "PERMISSION_ERROR",
        ErrorCode.FileIoError => "FILE_IO_ERROR",
        ErrorCode.OutOfMemory => "OUT_OF_MEMORY",
        ErrorCode.GenerationLimit => "GENERATION_LIMIT",
        ErrorCode.Cancelled => "CANCELLED",
        _ => throw new ArgumentOutOfRangeException(
            nameof(code),
            code,
            "ErrorCode is missing a wire-string mapping. Update ErrorCodes.ToWireString."),
    };
}
