// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Errors;

/// <summary>
/// Thrown when an SDK-backed IPC operation is invoked while the daemon is in
/// Bootstrap or Initializing state — i.e., the daemon process is up and the
/// transport is open, but <see cref="DaemonState"/> is not yet Ready.
/// Maps to <see cref="ErrorCode.ServerError"/> (exit code 4).
/// </summary>
/// <remarks>
/// Per the allowed-op matrix, this is returned for SDK ops dispatched
/// during Bootstrap/Initializing. <see cref="State"/> records the observed
/// daemon state at the moment of dispatch so callers can render a precise
/// hint (e.g., "EP downloads in progress" when state is Initializing).
/// </remarks>
public sealed class DaemonNotReadyException : FoundryException
{
    /// <summary>The daemon-reported state at the moment the op was dispatched.</summary>
    public DaemonState State { get; }

    public DaemonNotReadyException(
        DaemonState state,
        string message,
        string? hint = null,
        Exception? innerException = null)
        : base(
            ErrorCode.ServerError,
            message,
            hint ?? "The daemon is starting. Run 'foundry server status' to monitor progress.",
            innerException)
    {
        State = state;
    }
}

/// <summary>
/// Daemon lifecycle states. Replicated in <see cref="DaemonNotReadyException"/>
/// so consumers don't take a transitive dep on a state-machine type that lives
/// elsewhere in the architecture.
/// </summary>
/// <remarks>
/// Wire serialization is the lower-case identifier (<c>"bootstrap"</c>,
/// <c>"initializing"</c>, <c>"ready"</c>, <c>"stopping"</c>, <c>"failed"</c>)
/// — the IPC JSON contract is the source of truth, this enum is the
/// in-process mirror. The <see cref="System.Text.Json.Serialization.JsonStringEnumMemberName"/>
/// attributes below pin the wire form so source-generated contexts on both
/// daemon and CLI sides round-trip the same strings used in
/// <c>IpcError</c> payloads (<c>{"state": "bootstrap"}</c>, etc.).
/// </remarks>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<DaemonState>))]
public enum DaemonState
{
    /// <summary>IPC server bound, SDK init not yet started.</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("bootstrap")]
    Bootstrap,

    /// <summary>SDK init / EP download in progress.</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("initializing")]
    Initializing,

    /// <summary>SDK ready; <c>daemon.json</c> written; SDK ops permitted.</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("ready")]
    Ready,

    /// <summary>Graceful shutdown in flight; no new SDK ops accepted.</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("stopping")]
    Stopping,

    /// <summary>Terminal — startup failed, only diagnostics ops permitted.</summary>
    [System.Text.Json.Serialization.JsonStringEnumMemberName("failed")]
    Failed,
}
