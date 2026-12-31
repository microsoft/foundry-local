// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Errors;

namespace Foundry.Core.Daemon.Ipc;

/// <summary>
/// Maps wire-level <see cref="IpcError"/> frames to the corresponding
/// <see cref="FoundryException"/> subtype so the CLI's
/// <c>ErrorClassifier</c> picks the right exit code and hint.
/// </summary>
/// <remarks>
/// Lives in <c>Foundry.Core</c> so it is reachable from both the IPC
/// transport (<c>Foundry.DaemonClient.Ipc.IpcClient</c>) and the higher-level
/// IPC services (<c>IpcChatService</c>, <c>IpcModelCatalogService</c>) that
/// receive <see cref="IpcError"/> frames in their streaming loops. Throwing a
/// generic <see cref="System.InvalidOperationException"/> here would
/// short-circuit the structured-error mapping in
/// <c>Foundry.Core.Errors.ErrorClassifier</c>.
/// </remarks>
public static class IpcErrorMapping
{
    private const string ReportHint = "Run 'foundry report' to capture diagnostics for a bug report.";
    private const string GenerationLimitHint = "Increase --max-tokens and try again.";

    /// <summary>Convert an IPC error frame into a typed <see cref="FoundryException"/>.</summary>
    public static FoundryException ToException(IpcError error)
    {
        ArgumentNullException.ThrowIfNull(error);
        var hint = error.Payload.ValueKind == JsonValueKind.Object
            && error.Payload.TryGetProperty("hint", out var hintProperty)
            && hintProperty.ValueKind == JsonValueKind.String
                ? hintProperty.GetString()
                : null;
        return error.ErrorKind switch
        {
            IpcErrorKinds.DaemonNotReady => new DaemonNotReadyException(
                ParseStateOrDefault(error.Payload, DaemonState.Initializing),
                error.Message,
                hint: hint),
            IpcErrorKinds.DaemonShuttingDown => new DaemonShuttingDownException(hint: hint),
            IpcErrorKinds.DaemonStartupFailed => new DaemonStartupFailedException(
                error.Payload.ValueKind == JsonValueKind.Object
                && error.Payload.TryGetProperty("diagnostic", out var diag)
                    ? diag.GetString() ?? error.Message
                    : error.Message,
                hint: hint),
            IpcErrorKinds.InvalidArgs => new FoundryException(
                ErrorCode.InvalidArgument,
                error.Message,
                hint),
            IpcErrorKinds.InvalidArgument => new FoundryException(
                ErrorCode.InvalidArgument,
                error.Message,
                hint),
            IpcErrorKinds.UnknownCommand => new FoundryException(
                ErrorCode.UnknownCommand,
                error.Message,
                hint ?? "Run 'foundry --help' to see available commands."),
            IpcErrorKinds.ModelNotFound => new FoundryException(
                ErrorCode.ModelNotFound,
                error.Message,
                hint ?? "Run 'foundry model list' to see available models."),
            IpcErrorKinds.ServerError => new ServerException(error.Message, hint),
            IpcErrorKinds.ResponsesOwnerLimit => new ServerException(
                error.Message, "Close or clear an existing image-chat conversation, then try again."),
            IpcErrorKinds.NetworkError => new NetworkException(error.Message, hint),
            IpcErrorKinds.SslError => new NetworkException(
                error.Message,
                hint,
                errorCode: ErrorCode.SslError),
            IpcErrorKinds.PermissionError => new PermissionException(error.Message, hint),
            IpcErrorKinds.FileIoError => new PermissionException(
                error.Message,
                hint,
                errorCode: ErrorCode.FileIoError),
            IpcErrorKinds.OutOfMemory => new FoundryException(
                ErrorCode.OutOfMemory,
                error.Message,
                hint ?? "Unload other models or choose a smaller model from 'foundry model list --variants'."),
            IpcErrorKinds.GenerationLimit => new FoundryException(
                ErrorCode.GenerationLimit,
                error.Message,
                hint ?? GenerationLimitHint),
            IpcErrorKinds.OperationCancelled => new FoundryException(
                ErrorCode.Cancelled,
                "Operation cancelled.",
                hint),
            IpcErrorKinds.InternalError => InternalFailure(error.Message, hint),
            IpcErrorKinds.OpHandlerFailed => HandlerFailure(error, hint),
            IpcErrorKinds.UnknownOp => InternalFailure(error.Message, hint),
            _ => new ServerException(
                $"IPC error '{error.ErrorKind}': {error.Message}",
                hint ?? ReportHint),
        };
    }

    /// <summary>Convert a classified CLI error code to its stable IPC discriminator.</summary>
    public static string ToErrorKind(ErrorCode code) => code switch
    {
        ErrorCode.InternalError => IpcErrorKinds.InternalError,
        ErrorCode.InvalidArgument => IpcErrorKinds.InvalidArgument,
        ErrorCode.UnknownCommand => IpcErrorKinds.UnknownCommand,
        ErrorCode.ModelNotFound => IpcErrorKinds.ModelNotFound,
        ErrorCode.ServerError => IpcErrorKinds.ServerError,
        ErrorCode.NetworkError => IpcErrorKinds.NetworkError,
        ErrorCode.SslError => IpcErrorKinds.SslError,
        ErrorCode.PermissionError => IpcErrorKinds.PermissionError,
        ErrorCode.FileIoError => IpcErrorKinds.FileIoError,
        ErrorCode.OutOfMemory => IpcErrorKinds.OutOfMemory,
        ErrorCode.GenerationLimit => IpcErrorKinds.GenerationLimit,
        ErrorCode.Cancelled => IpcErrorKinds.OperationCancelled,
        _ => throw new ArgumentOutOfRangeException(
            nameof(code),
            code,
            "ErrorCode is missing an IPC error-kind mapping."),
    };

    private static FoundryException InternalFailure(string message, string? hint) =>
        new(ErrorCode.InternalError, message, hint ?? ReportHint);

    private static FoundryException HandlerFailure(IpcError error, string? hint)
    {
        if (error.OpId is not (IpcOps.ChatComplete or IpcOps.ResponsesComplete))
        {
            return new ServerException(error.Message, hint ?? ReportHint);
        }

        // Legacy diagnostics can tailor tentative advice, never the error category.
        var message = error.Message.Replace('_', ' ').Replace('-', ' ');
        var possibleContextOverflow =
            (message.Contains("context", StringComparison.OrdinalIgnoreCase)
                || message.Contains("prompt", StringComparison.OrdinalIgnoreCase)
                || message.Contains("input", StringComparison.OrdinalIgnoreCase))
            && (message.Contains("exceed", StringComparison.OrdinalIgnoreCase)
                || message.Contains("too long", StringComparison.OrdinalIgnoreCase)
                || message.Contains("overflow", StringComparison.OrdinalIgnoreCase));
        var prefix = possibleContextOverflow
            ? "The input may exceed the model's context capacity; "
            : "If the input exceeds the model's context capacity, ";
        return new ServerException(
            error.Message,
            hint ?? (prefix + "shorten the prompt or history, start a fresh session, or use fewer or smaller images. "
                + ReportHint));
    }

    /// <summary>
    /// Parse the lower-case wire <see cref="DaemonState"/> string (e.g.
    /// <c>"initializing"</c>) out of an <see cref="IpcError.Payload"/> built
    /// by the daemon's not-ready dispatch path. Returns <paramref name="fallback"/>
    /// when the payload doesn't carry a recognized state.
    /// </summary>
    public static DaemonState ParseStateOrDefault(JsonElement payload, DaemonState fallback)
    {
        if (payload.ValueKind != JsonValueKind.Object) return fallback;
        if (!payload.TryGetProperty("state", out var stateProp)) return fallback;
        if (stateProp.ValueKind != JsonValueKind.String) return fallback;
        return stateProp.GetString() switch
        {
            "bootstrap" => DaemonState.Bootstrap,
            "initializing" => DaemonState.Initializing,
            "ready" => DaemonState.Ready,
            "stopping" => DaemonState.Stopping,
            "failed" => DaemonState.Failed,
            _ => fallback,
        };
    }
}
