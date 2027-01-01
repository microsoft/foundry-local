// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Foundry.Core.Daemon.Ipc;

/// <summary>
/// IPC request — CLI → daemon (or, in test scenarios, daemon → CLI). Carries
/// the op identifier and an opaque <see cref="Args"/> payload that the
/// handler deserializes with its op-specific source-gen context.
/// </summary>
/// <param name="OpId">
/// Short op identifier (e.g., <c>"catalog.list"</c>, <c>"model.download"</c>,
/// <c>"daemon.status"</c>). The full canonical set lives in
/// <c>Foundry.Daemon.Ipc.IpcOpRegistry</c>.
/// </param>
/// <param name="Args">
/// Op-specific argument payload. Wire-encoded as the raw JSON for the args
/// type the op declares; if the op has no args the value is
/// <see cref="JsonValueKind.Null"/> or <see cref="JsonValueKind.Undefined"/>.
/// </param>
public sealed record IpcRequest(
    [property: JsonPropertyName("op_id")] string OpId,
    [property: JsonPropertyName("args")] JsonElement Args)
    : IpcMessage;

/// <summary>
/// Terminal success response to an <see cref="IpcRequest"/>. Carries the
/// op-specific <see cref="Result"/> payload.
/// </summary>
/// <param name="OpId">Echoed from the originating request for debuggability.</param>
/// <param name="Result">Op-specific result payload (raw JSON).</param>
public sealed record IpcResponse(
    [property: JsonPropertyName("op_id")] string OpId,
    [property: JsonPropertyName("result")] JsonElement Result)
    : IpcMessage;

/// <summary>
/// Streaming progress update for a long-running op (downloads, EP install,
/// chat token streams, etc.). Multiple <see cref="IpcProgress"/> messages may
/// be sent with the same <see cref="IpcMessage.CorrelationId"/>; the op
/// terminates with an <see cref="IpcResponse"/> or <see cref="IpcError"/>.
/// </summary>
/// <param name="OpId">Echoed from the originating request.</param>
/// <param name="Stage">Short identifier for the current pipeline stage (for example "downloading", "ep_install").</param>
/// <param name="Percent">Optional 0..100 progress; <c>null</c> when indeterminate.</param>
/// <param name="Message">Optional human-readable status text.</param>
/// <param name="Payload">Optional structured payload for op-specific progress data (bytes/sec, ETA, etc.).</param>
public sealed record IpcProgress(
    [property: JsonPropertyName("op_id")] string OpId,
    [property: JsonPropertyName("stage")] string Stage,
    [property: JsonPropertyName("percent")] double? Percent,
    [property: JsonPropertyName("message")] string? Message,
    [property: JsonPropertyName("payload")] JsonElement Payload)
    : IpcMessage;

/// <summary>
/// Free-form stream event — used by ops whose payload is not a discrete
/// "progress" update (chat tokens, transcript fragments, log-tail lines).
/// Distinguished from <see cref="IpcProgress"/> so consumers can render them
/// differently (no progress bar, just append-to-stream).
/// </summary>
/// <param name="OpId">Echoed from the originating request.</param>
/// <param name="EventType">Op-specific event discriminator (for example "token", "log_line").</param>
/// <param name="Payload">Event payload (raw JSON).</param>
public sealed record IpcStreamEvent(
    [property: JsonPropertyName("op_id")] string OpId,
    [property: JsonPropertyName("event_type")] string EventType,
    [property: JsonPropertyName("payload")] JsonElement Payload)
    : IpcMessage;

/// <summary>
/// Terminal error response to an <see cref="IpcRequest"/>. Carries a
/// classified <see cref="ErrorKind"/> the client maps back to the
/// appropriate <c>Foundry.Core.Errors</c> exception type.
/// </summary>
/// <param name="OpId">Echoed from the originating request.</param>
/// <param name="ErrorKind">
/// Classifier (for example <c>"daemon_not_ready"</c>,
/// <c>"daemon_shutting_down"</c>, <c>"daemon_startup_failed"</c>,
/// <c>"op_handler_failed"</c>). Mirrors reject codes.
/// </param>
/// <param name="Message">Diagnostic message for the user / log.</param>
/// <param name="Payload">
/// Optional structured payload — e.g., the reported daemon state for
/// <c>"daemon_not_ready"</c>, or the recorded startup diagnostic for
/// <c>"daemon_startup_failed"</c>.
/// </param>
public sealed record IpcError(
    [property: JsonPropertyName("op_id")] string OpId,
    [property: JsonPropertyName("error_kind")] string ErrorKind,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("payload")] JsonElement Payload)
    : IpcMessage;

/// <summary>
/// IPC error-kind discriminators used in <see cref="IpcError.ErrorKind"/>.
/// Centralised so the dispatcher (server-side) and the client (CLI-side
/// classifier) cannot drift.
/// </summary>
public static class IpcErrorKinds
{
    /// <summary>Classified internal failure without daemon-health evidence.</summary>
    public const string InternalError = "internal_error";

    /// <summary>Invalid caller input or SDK usage.</summary>
    public const string InvalidArgument = "invalid_argument";

    /// <summary>Unknown CLI command propagated through an IPC-backed handler.</summary>
    public const string UnknownCommand = "unknown_command";

    /// <summary>Requested model was not found.</summary>
    public const string ModelNotFound = "model_not_found";

    /// <summary>Explicit daemon/server failure.</summary>
    public const string ServerError = "server_error";

    /// <summary>Network failure reported by the SDK or transport.</summary>
    public const string NetworkError = "network_error";

    /// <summary>SSL/TLS failure.</summary>
    public const string SslError = "ssl_error";

    /// <summary>Permission failure.</summary>
    public const string PermissionError = "permission_error";

    /// <summary>File or device I/O failure.</summary>
    public const string FileIoError = "file_io_error";

    /// <summary>Insufficient memory.</summary>
    public const string OutOfMemory = "out_of_memory";

    /// <summary>Generation stopped at the configured output-token limit.</summary>
    public const string GenerationLimit = "generation_limit";

    /// <summary>The owning Responses connection is no longer available.</summary>
    public const string ResponsesOwnerClosed = "responses_owner_closed";

    /// <summary>The daemon has no available Responses owner slot.</summary>
    public const string ResponsesOwnerLimit = "responses_owner_limit";

    /// <summary>Operation was cancelled without a caller-cancelled connection.</summary>
    public const string OperationCancelled = "operation_cancelled";

    /// <summary>Op rejected because daemon is in Bootstrap or Initializing.</summary>
    public const string DaemonNotReady = "daemon_not_ready";

    /// <summary>Op rejected because daemon is in Stopping.</summary>
    public const string DaemonShuttingDown = "daemon_shutting_down";

    /// <summary>Op rejected because daemon is in Failed (replays original diagnostic).</summary>
    public const string DaemonStartupFailed = "daemon_startup_failed";

    /// <summary>Op id is not registered with the dispatcher.</summary>
    public const string UnknownOp = "unknown_op";

    /// <summary>Handler ran but threw — generic carrier for handler exceptions.</summary>
    public const string OpHandlerFailed = "op_handler_failed";

    /// <summary>Request payload could not be deserialized into the op's args type.</summary>
    public const string InvalidArgs = "invalid_args";
}
