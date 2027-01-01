// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization;
using Foundry.Core.Errors;

namespace Foundry.Core.Daemon.Ipc.Contracts;

/// <summary>
/// Empty request / response payload for ops that don't need typed data
/// in either direction (e.g. <c>daemon.status</c>, <c>catalog.list</c>).
/// </summary>
public sealed record EmptyArgs();

/// <summary>
/// Response for <c>daemon.status</c>. <see cref="Diagnostic"/> is populated
/// only when <see cref="State"/> is <see cref="DaemonState.Failed"/>.
/// </summary>
public sealed record DaemonStatusResponse(
    [property: JsonPropertyName("state")] DaemonState State,
    [property: JsonPropertyName("diagnostic")] string? Diagnostic);

/// <summary>
/// Request envelope for <c>daemon.startup.subscribe</c>. The daemon streams
/// startup progress events until it reaches Ready or Failed.
/// </summary>
public sealed record DaemonStartupSubscribeArgs();

/// <summary>
/// Response for <c>daemon.web-urls</c>. Daemon returns this only in Ready
/// (per the op matrix); used by <c>server start</c> / <c>server status</c>
/// to surface the SDK's OpenAI-compatible URLs.
/// </summary>
public sealed record DaemonWebUrlsResponse(
    [property: JsonPropertyName("web_urls")] string[] WebUrls);

/// <summary>
/// Mid-stream startup event delivered as the payload of an
/// <see cref="IpcStreamEvent"/> while the daemon is in Bootstrap or
/// Initializing. Heartbeats reset the inactivity timer ; state
/// transitions are also delivered as events so the CLI can react without
/// re-polling <c>daemon.status</c>.
/// </summary>
public sealed record DaemonStartupEvent
{
    /// <summary>The kind of event — heartbeat, ep-progress, or state change.</summary>
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }

    /// <summary>State at the time of the event (always populated).</summary>
    [JsonPropertyName("state")]
    public required DaemonState State { get; init; }

    /// <summary>For ep-progress: EP name (e.g. <c>WebGpuExecutionProvider</c>).</summary>
    [JsonPropertyName("ep_name")]
    public string? EpName { get; init; }

    /// <summary>For ep-list: all EP names the daemon plans to download/register.</summary>
    [JsonPropertyName("ep_names")]
    public string[]? EpNames { get; init; }

    /// <summary>For ep-progress: percent in [0, 100].</summary>
    [JsonPropertyName("percent")]
    public double? Percent { get; init; }

    /// <summary>Free-form human-readable message.</summary>
    [JsonPropertyName("message")]
    public string? Message { get; init; }

    /// <summary>For Failed transitions: recorded diagnostic.</summary>
    [JsonPropertyName("diagnostic")]
    public string? Diagnostic { get; init; }
}
