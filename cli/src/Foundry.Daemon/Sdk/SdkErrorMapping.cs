// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Microsoft.AI.Foundry.Local;

namespace Foundry.Daemon.Sdk;

internal static class SdkErrorMapping
{
    private const string ReportHint = "Run 'foundry report' to capture diagnostics for a bug report.";

    internal static FoundryException ToException(
        FoundryLocalException exception,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var codedException = FindCodedException(exception);

        if (codedException.ErrorCode == FoundryLocalErrorCode.OperationCancelled
            && cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("Operation cancelled.", exception, cancellationToken);
        }

        var nestedDiagnostic = ReferenceEquals(exception, codedException)
            ? string.Empty
            : $" {codedException.Message}";
        return codedException.ErrorCode switch
        {
            FoundryLocalErrorCode.Network => new NetworkException(
                codedException.Message,
                innerException: exception),
            FoundryLocalErrorCode.InvalidArgument or FoundryLocalErrorCode.InvalidUsage =>
                new FoundryException(
                    ErrorCode.InvalidArgument,
                    codedException.Message,
                    hint: GetCudaRuntimeHint(codedException.Message),
                    innerException: exception),
            FoundryLocalErrorCode.OperationCancelled => new FoundryException(
                ErrorCode.Cancelled,
                "Operation cancelled.",
                innerException: exception),
            FoundryLocalErrorCode.Internal => InternalFailure(
                $"The Foundry Local runtime reported an internal error. {codedException.Message}",
                exception),
            FoundryLocalErrorCode.NotImplemented => InternalFailure(
                $"The requested operation is not supported by this Foundry Local runtime.{nestedDiagnostic}",
                exception),
            FoundryLocalErrorCode.Ok => InternalFailure(
                "The Foundry Local SDK returned an error with an invalid success code.",
                exception),
            null => InternalFailure(
                "The Foundry Local SDK returned an error without an error code.",
                exception),
            _ => InternalFailure(
                "The Foundry Local SDK returned an unrecognized error code.",
                exception),
        };
    }

    internal static FoundryLocalException FindCodedException(FoundryLocalException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is FoundryLocalException { ErrorCode: not null } coded)
            {
                return coded;
            }
        }
        return exception;
    }

    private static FoundryException InternalFailure(
        string message,
        FoundryLocalException innerException)
    {
        return new(
            ErrorCode.InternalError,
            message,
            GetCudaRuntimeHint(FindCodedException(innerException).Message) ?? ReportHint,
            innerException);
    }

    private static string? GetCudaRuntimeHint(string message) =>
        message.Contains("CUDAExecutionProvider", StringComparison.Ordinal) &&
        message.Contains("not registered", StringComparison.OrdinalIgnoreCase)
            ? "Install compatible CUDA and cuDNN runtimes separately and add their runtime directories to PATH " +
              "(Windows) or LD_LIBRARY_PATH (Linux), then run 'foundry server restart'."
            : null;
}
