// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

namespace Foundry.Core.Errors;

/// <summary>
/// Maps raw runtime / SDK exceptions onto the <see cref="FoundryException"/>
/// hierarchy. Type-only — never inspects exception messages
/// for command-line rendering.
/// </summary>
/// <remarks>
/// <para>
/// This is the single seam where SDK exception types are referenced. The wrapped
/// <see cref="FoundryException"/> never re-exposes them on its public surface —
/// only the SDK's <c>Message</c> string is forwarded — preserving SDK DTO
/// isolation.
/// </para>
/// <para>
/// <b>Thread-safety:</b> stateless and fully thread-safe. Safe to call concurrently
/// from any number of threads — important for future phases that will fan out work
/// (parallel command execution, server request handling, background diagnostics).
/// </para>
/// <para>
/// Classification rules, in order:
/// <list type="number">
///   <item><see cref="FoundryException"/> → returned unchanged (idempotent).</item>
///   <item><see cref="OperationCanceledException"/> (incl. <see cref="TaskCanceledException"/>) →
///     <see cref="ErrorCode.Cancelled"/>, unless it wraps a <see cref="TimeoutException"/>
///     (HttpClient timeout pattern), in which case → <see cref="ErrorCode.NetworkError"/>.</item>
///   <item><see cref="OutOfMemoryException"/> → <see cref="InsufficientMemoryException"/>.</item>
///   <item><see cref="HttpRequestException"/> →
///     SSL (inner <see cref="AuthenticationException"/>) /
///     Network (inner <see cref="SocketException"/>) /
///     Server (HTTP 5xx via <see cref="HttpRequestException.StatusCode"/>) /
///     Network (default).</item>
///   <item><see cref="SocketException"/> (top-level) → <see cref="NetworkException"/>.</item>
///   <item><see cref="UnauthorizedAccessException"/> → <see cref="PermissionException"/> (PermissionError).</item>
///   <item><see cref="IOException"/> → <see cref="PermissionException"/> (FileIoError).</item>
///   <item><see cref="FoundryLocalException"/> → <see cref="ServerException"/> with the SDK's message verbatim.</item>
///   <item>Anything else → generic <see cref="FoundryException"/> with
///     <see cref="ErrorCode.InternalError"/>, hint pointing at <c>foundry report</c>.</item>
/// </list>
/// </remarks>
public static class ErrorClassifier
{
    /// <summary>
    /// Wrap <paramref name="exception"/> into a <see cref="FoundryException"/>.
    /// Idempotent — already-classified exceptions are returned unchanged.
    /// </summary>
    public static FoundryException Classify(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        // Already classified — pass through unchanged.
        if (exception is FoundryException already)
        {
            return already;
        }

        // Cancellation: clean exit unless it's actually an HTTP timeout
        // (HttpClient throws TaskCanceledException(TimeoutException) on timeout).
        if (exception is OperationCanceledException oce)
        {
            if (oce.InnerException is TimeoutException)
            {
                return new NetworkException(
                    "Network connection timed out.",
                    innerException: oce);
            }

            return new FoundryException(
                ErrorCode.Cancelled,
                "Operation cancelled.",
                hint: null,
                innerException: oce);
        }

        if (exception is OutOfMemoryException oom)
        {
            return new InsufficientMemoryException(innerException: oom);
        }

        if (exception is HttpRequestException http)
        {
            return ClassifyHttp(http);
        }

        if (exception is SocketException sock)
        {
            return new NetworkException(
                "Network connection failed.",
                innerException: sock);
        }

        if (exception is UnauthorizedAccessException unauthorized)
        {
            return new PermissionException(
                "Permission denied accessing file or directory.",
                errorCode: ErrorCode.PermissionError,
                innerException: unauthorized);
        }

        if (exception is IOException io)
        {
            return new PermissionException(
                "Cannot access file or directory.",
                errorCode: ErrorCode.FileIoError,
                innerException: io);
        }

        if (IsFoundryLocalException(exception))
        {
            return new ServerException(exception.Message, innerException: exception);
        }

        // Catch-all. Hint points at the diagnostics command so the user
        // gets an actionable next step.
        return new FoundryException(
            ErrorCode.InternalError,
            "An internal error occurred.",
            hint: "Run 'foundry report' to capture diagnostics for a bug report.",
            innerException: exception);
    }

    private static FoundryException ClassifyHttp(HttpRequestException http)
    {
        // Inner-type checks first — they are more specific than the HTTP status
        // code, which is often null when the failure happened before any
        // response was received.
        if (http.InnerException is AuthenticationException)
        {
            return new NetworkException(
                "SSL/TLS connection failed.",
                errorCode: ErrorCode.SslError,
                innerException: http);
        }

        if (http.InnerException is SocketException)
        {
            return new NetworkException(
                "Network connection failed.",
                innerException: http);
        }

        // HTTP 5xx → server-class. StatusCode is nullable on this type.
        if (http.StatusCode is HttpStatusCode status && (int)status >= 500 && (int)status < 600)
        {
            return new ServerException(
                "Foundry service returned an error.",
                innerException: http);
        }

        // Default: generic network failure.
        return new NetworkException(
            "Network connection failed.",
            innerException: http);
    }

    private static bool IsFoundryLocalException(Exception exception)
    {
        for (var type = exception.GetType(); type is not null; type = type.BaseType)
        {
            if (type.FullName == "Microsoft.AI.Foundry.Local.FoundryLocalException")
            {
                return true;
            }
        }

        return false;
    }
}
