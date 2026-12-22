// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;
using Foundry.Core.Daemon.Ipc.Contracts;

namespace Foundry.Core.Daemon.Ipc;

/// <summary>
/// Source-generated JSON serialization context for the IPC envelope and
/// its derived variants.
/// </summary>
/// <remarks>
/// <para>
/// Per-op argument and result DTOs are NOT registered here — each op family
/// (catalog.*, model.*, chat.*, daemon.*) registers its own
/// <see cref="JsonSerializerContext"/> in its owning project. The dispatcher
/// glue is responsible for handing the right context to the right op so the
/// AOT trim graph stays narrow.
/// </para>
/// <para>
/// Naming policy is left at the default (PascalCase) and overridden per-
/// property by <see cref="JsonPropertyNameAttribute"/> on the variant
/// records — gives us per-record control without imposing a global
/// transformation on every consumer's payload DTO.
/// </para>
/// </remarks>
[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    WriteIndented = false,
    GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(IpcMessage))]
[JsonSerializable(typeof(IpcRequest))]
[JsonSerializable(typeof(IpcResponse))]
[JsonSerializable(typeof(IpcProgress))]
[JsonSerializable(typeof(IpcStreamEvent))]
[JsonSerializable(typeof(IpcError))]
[JsonSerializable(typeof(IpcErrorPayload))]
[JsonSerializable(typeof(DaemonHandshakeMessage))]
public sealed partial class IpcJsonContext : JsonSerializerContext
{
}
