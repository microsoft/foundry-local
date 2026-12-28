// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization;
using Foundry.Core.Daemon.Ipc;

namespace Foundry.Daemon.Ipc;

/// <summary>
/// Per-connection writer surface that <see cref="IpcDispatcher"/> hands to
/// op handlers. Carries no state of its own — the implementation is the
/// per-connection serializer that backs the underlying NDJSON stream.
/// </summary>
/// <remarks>
/// Methods are safe to call from one logical handler at a time. The
/// dispatcher serializes per-connection (one in-flight request per
/// connection in v1), so handlers don't need to coordinate with each
/// other.
/// </remarks>
public interface IIpcResponseChannel
{
    Task SendProgressAsync(string correlationId, string opId, string stage, double? percent, string? message, JsonElement payload, CancellationToken cancellationToken);
    Task SendStreamEventAsync(string correlationId, string opId, string eventType, JsonElement payload, CancellationToken cancellationToken);
    Task SendResponseAsync(string correlationId, string opId, JsonElement result, CancellationToken cancellationToken);
    Task SendErrorAsync(string correlationId, string opId, string errorKind, string message, JsonElement payload, CancellationToken cancellationToken);
}

/// <summary>Helpers for building JSON payloads used by the dispatcher.</summary>
internal static class JsonElementHelpers
{
    /// <summary>A reusable <c>null</c> JSON element (no allocation per call).</summary>
    public static JsonElement NullElement { get; } = JsonDocument.Parse("null").RootElement.Clone();

    /// <summary>
    /// A reusable empty-object JSON element (<c>{}</c>). Use as the payload of
    /// <see cref="IIpcResponseChannel.SendResponseAsync"/> for void-returning
    /// ops whose declared CLI-side response type is <c>EmptyArgs</c> — sending
    /// JSON <c>null</c> instead causes the CLI's deserializer to materialize
    /// <c>null</c> and fail the unary-response contract.
    /// </summary>
    public static JsonElement EmptyObjectElement { get; } = JsonDocument.Parse("{}").RootElement.Clone();
}

/// <summary>
/// Source-gen JSON context for dispatcher-internal payloads. Kept tiny —
/// only the small DTOs the dispatcher itself constructs (e.g., the
/// startup-failure diagnostic envelope) belong here. Op handler payloads
/// use their own contexts.
/// </summary>
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(DiagnosticPayload))]
internal sealed partial class DaemonDispatcherJsonContext : JsonSerializerContext
{
}

internal sealed record DiagnosticPayload([property: JsonPropertyName("diagnostic")] string Diagnostic);
