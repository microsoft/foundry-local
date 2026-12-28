// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Errors;

/// <summary>
/// File / directory / device permission or I/O error. Exit code 6.
/// Use <see cref="ErrorCode.PermissionError"/> for ACL-style failures and
/// <see cref="ErrorCode.FileIoError"/> for generic I/O.
/// </summary>
public sealed class PermissionException : FoundryException
{
    public PermissionException(
        string message,
        string? hint = null,
        ErrorCode errorCode = ErrorCode.PermissionError,
        Exception? innerException = null)
        : base(
            EnsurePermissionClass(errorCode),
            message,
            hint ?? "Check permissions and available disk space.",
            innerException)
    {
    }

    private static ErrorCode EnsurePermissionClass(ErrorCode code) => code switch
    {
        ErrorCode.PermissionError or ErrorCode.FileIoError => code,
        _ => throw new ArgumentOutOfRangeException(nameof(code),
            $"PermissionException only supports PermissionError or FileIoError, got {code}."),
    };
}
