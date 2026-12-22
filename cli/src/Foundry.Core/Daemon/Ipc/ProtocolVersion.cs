// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Daemon.Ipc;

/// <summary>
/// Compiled-in IPC wire-protocol version. Distinct from
/// <c>daemon_version</c> / <c>package_version</c> / <c>sdk_version</c> —
/// those are informational; <see cref="Current"/> is the only field that
/// gates compatibility.
/// </summary>
/// <remarks>
/// <para>
/// Bump <see cref="Current"/> whenever the IPC envelope schema, op-payload
/// schemas, operation set, or framing change in a way that an older peer
/// cannot safely handle.
/// Additive payload changes that older clients ignore safely don't require
/// a bump — but err on the side of bumping.
/// </para>
/// <para>
/// Both sides exchange the version on connect via the
/// <see cref="DaemonHandshakeMessage"/>. A mismatch triggers
/// <see cref="Errors.DaemonProtocolVersionMismatchException"/> on the CLI
/// side; the daemon closes the connection. App-version mismatch (CLI vs
/// daemon at the same protocol version) is a soft warning, not a throw.
/// </para>
/// </remarks>
public static class ProtocolVersion
{
    /// <summary>Protocol version baked into this build of <c>Foundry.Core</c>.</summary>
    public const int Current = 3;
}
