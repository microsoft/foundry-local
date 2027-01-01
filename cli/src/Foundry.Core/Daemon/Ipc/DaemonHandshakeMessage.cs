// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;

namespace Foundry.Core.Daemon.Ipc;

/// <summary>
/// First message exchanged on every CLI ↔ daemon connection.
/// </summary>
/// <remarks>
/// <para>
/// The client opens the transport, sends a handshake, and reads back the
/// daemon's handshake reply. Both sides compare <see cref="ProtocolVersion"/>
/// against <see cref="Foundry.Core.Daemon.Ipc.ProtocolVersion.Current"/>
/// — mismatch is a hard fail
/// (<see cref="Errors.DaemonProtocolVersionMismatchException"/>). App-version
/// mismatch (<see cref="AppVersion"/> differs across CLI/daemon at the same
/// protocol version) is a soft warning.
/// </para>
/// <para>
/// <see cref="Role"/> identifies the sender ("client" / "server") so a stray
/// packet can be diagnosed quickly during dev — the daemon never accepts a
/// "server" handshake from the wire and vice versa.
/// </para>
/// </remarks>
/// <param name="Role">Sender role ("client" or "server"). See <see cref="HandshakeRoles"/>.</param>
/// <param name="ProtocolVersion">Sender's compiled-in protocol version.</param>
/// <param name="AppVersion">Sender's informational app version (e.g., "0.1.0"). Soft compare.</param>
public sealed record DaemonHandshakeMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("protocol_version")] int ProtocolVersion,
    [property: JsonPropertyName("app_version")] string AppVersion)
    : IpcMessage
{
    [JsonPropertyName("responses_ownership")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsResponsesOwnership { get; init; }
}

/// <summary>Stable role tokens for <see cref="DaemonHandshakeMessage.Role"/>.</summary>
public static class HandshakeRoles
{
    public const string Client = "client";
    public const string Server = "server";
}
