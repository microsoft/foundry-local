// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Daemon.Lifecycle;

/// <summary>
/// Aggregates the parsed command-line options the daemon host hands to its
/// lifecycle delegate. Lives next to <see cref="DefaultDaemonLifecycle"/> so
/// callers (host + tests) and producer (lifecycle) share one shape.
/// </summary>
/// <param name="Level">Parsed <c>--log-level</c>.</param>
/// <param name="LogLevelSpecified">
/// <see langword="true"/> when <c>--log-level</c> was supplied explicitly.
/// Retained so the host can preserve explicit-vs-default parse state for tests
/// and diagnostics; daemon and SDK/Core logging both use <see cref="Level"/>.
/// </param>
/// <param name="PortOverride">
/// Optional <c>--port</c> override for the SDK web service. <c>null</c> means
/// "use the daemon default" — an OS-assigned ephemeral port. Honoured only on
/// the spawning CLI process — later CLI invocations reach the same daemon and
/// inherit the port whoever won the spawn race chose.
/// </param>
/// <param name="IdleTimeout">
/// Optional <c>--idle-timeout</c> (in minutes on the wire, modelled here as a
/// <see cref="TimeSpan"/>). When non-null and positive the lifecycle wires an
/// <see cref="IdleTimeoutMonitor"/> that triggers shutdown after the configured
/// quiet period.
/// </param>
/// <param name="CacheDirectory">
/// Optional model cache directory override. Fixed at SDK creation time for the
/// daemon process lifetime.
/// </param>
internal sealed record DaemonRuntimeOptions(
    LogLevel Level,
    bool LogLevelSpecified,
    int? PortOverride,
    TimeSpan? IdleTimeout,
    string? CacheDirectory = null);
