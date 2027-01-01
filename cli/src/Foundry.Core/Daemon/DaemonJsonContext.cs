// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Core.Daemon;

/// <summary>
/// Source-generated JSON serialization context for the daemon discovery file
/// (<c>~/.foundry/daemon.json</c>) and CLI-side IPC handshake DTOs that share
/// its property naming convention.
/// </summary>
/// <remarks>
/// <para>
/// AOT requirement: every type ever passed to a serializer in this assembly
/// must appear here as a <c>[JsonSerializable]</c> attribute. The
/// <see cref="JsonSerializerDefaults.General"/> defaults are used with
/// <see cref="JsonNamingPolicy.SnakeCaseLower"/> applied so the on-disk schema
/// stays <c>pid</c> / <c>web_urls</c> / <c>protocol_version</c> / etc. per
/// without us having to attribute every field individually.
/// </para>
/// <para>
/// Kept separate from <see cref="IpcJsonContext"/> on purpose: the discovery
/// file's schema is a stable on-disk artifact (independent of the IPC wire
/// protocol's polymorphic envelope), and a separate context lets us evolve
/// the two surfaces independently.
/// </para>
/// </remarks>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    WriteIndented = true,
    GenerationMode = JsonSourceGenerationMode.Default)]
[JsonSerializable(typeof(DaemonDiscoveryInfo))]
public sealed partial class DaemonJsonContext : JsonSerializerContext
{
}
