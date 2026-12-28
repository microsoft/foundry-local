// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using System.Text.Json.Serialization;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Daemon.Ipc;
using Foundry.Daemon.Lifecycle;
using Foundry.Daemon.Lifecycle.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using CoreState = Foundry.Core.Errors.DaemonState;
using LifecycleState = Foundry.Daemon.Lifecycle.DaemonState;

namespace Foundry.Daemon.Composition;

/// <summary>
/// Source-gen JSON context for handler-side payload serialization. Lives in
/// <c>Foundry.Daemon</c> because it's daemon-internal — the CLI never sees
/// it. Includes only the response payloads the lifecycle handlers actually
/// emit (status, web-urls, startup events).
/// </summary>
[JsonSourceGenerationOptions]
[JsonSerializable(typeof(DaemonStatusResponse))]
[JsonSerializable(typeof(DaemonWebUrlsResponse))]
[JsonSerializable(typeof(DaemonStartupEvent))]
internal sealed partial class LifecycleHandlersJsonContext : JsonSerializerContext { }

/// <summary>
/// Wires the <see cref="OpFamily.Lifecycle"/> op handlers onto an
/// <see cref="IpcDispatcher"/>. SDK-family ops are intentionally not
/// registered here — they're owned by the SDK bootstrap composition
/// composition. The dispatcher's per-request fallback returns a clear
/// "registered but no handler" error if a CLI invokes an SDK op before
/// the SDK layer is wired.
/// </summary>
internal static class LifecycleHandlerRegistration
{
    /// <summary>
    /// Registers handlers for every <see cref="OpFamily.Lifecycle"/> op in
    /// <see cref="IpcOpRegistry.KnownOps"/>:
    /// <c>daemon.status</c>, <c>daemon.shutdown</c>,
    /// <c>daemon.startup.subscribe</c>, <c>daemon.web-urls</c>, and
    /// <c>server.logs.tail</c>. Each handler honours the admit
    /// matrix indirectly — the dispatcher gate has already passed by the
    /// time the handler runs, so handlers can assume their op is allowed
    /// in the current state.
    /// </summary>
    public static void RegisterAll(
        IpcDispatcher dispatcher,
        DaemonStateMachine state,
        ISdkBootstrap sdk,
        StartupEventHub startupEvents,
        Action requestShutdown,
        ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(startupEvents);
        ArgumentNullException.ThrowIfNull(requestShutdown);

        var logger = loggerFactory?.CreateLogger("Foundry.Daemon.Lifecycle.Handlers")
                     ?? NullLogger.Instance;

        dispatcher.RegisterHandler(IpcOps.DaemonStatus,
            async (req, channel, ct) =>
            {
                var current = DaemonStateMap.ToWire(state.Current);
                var diagnostic = current == CoreState.Failed
                    ? state.FailureDiagnostic?.ToString()
                    : null;
                var payload = JsonSerializer.SerializeToElement(
                    new DaemonStatusResponse(current, diagnostic),
                    LifecycleHandlersJsonContext.Default.DaemonStatusResponse);
                await channel.SendResponseAsync(req.CorrelationId, req.OpId, payload, ct).ConfigureAwait(false);
            });

        dispatcher.RegisterHandler(IpcOps.DaemonShutdown,
            async (req, channel, ct) =>
            {
                logger.LogInformation("daemon.shutdown received over IPC; signalling lifecycle shutdown");
                requestShutdown();
                await channel.SendResponseAsync(
                    req.CorrelationId, req.OpId,
                    JsonElementHelpers.EmptyObjectElement,
                    ct).ConfigureAwait(false);
            });

        dispatcher.RegisterHandler(IpcOps.DaemonWebUrls,
            async (req, channel, ct) =>
            {
                // Dispatcher already gated this op to Ready, so
                // the SDK web-service URLs are valid to return here.
                var payload = JsonSerializer.SerializeToElement(
                    new DaemonWebUrlsResponse(sdk.GetWebUrls()),
                    LifecycleHandlersJsonContext.Default.DaemonWebUrlsResponse);
                await channel.SendResponseAsync(req.CorrelationId, req.OpId, payload, ct).ConfigureAwait(false);
            });

        dispatcher.RegisterHandler(IpcOps.DaemonStartupSubscribe,
            (req, channel, ct) => StreamStartupAsync(startupEvents, channel, req, ct));

        dispatcher.RegisterHandler(IpcOps.ServerLogsTail,
            async (req, channel, ct) =>
            {
                // server.logs.tail is admitted in every state by the design requirement
                // matrix but the actual tail implementation is deferred to
                // Log tailing is not implemented yet. Fail with a clear
                // classification so a CLI test run gets a deterministic shape
                // rather than a hang.
                await channel.SendErrorAsync(
                    req.CorrelationId, req.OpId,
                    IpcErrorKinds.OpHandlerFailed,
                    "server.logs.tail handler is not yet implemented.",
                    JsonElementHelpers.NullElement,
                    ct).ConfigureAwait(false);
            });
    }

    /// <summary>
    /// Drives <c>daemon.startup.subscribe</c>: emits a single state event
    /// for the current state and then watches the state machine for
    /// transitions until the daemon reaches Ready or Failed (terminal for
    /// the subscription's purpose). This op is also valid in
    /// Failed for diagnostic replay — in that case the handler emits the
    /// recorded diagnostic and immediately terminates.
    /// </summary>
    private static async Task StreamStartupAsync(
        StartupEventHub startupEvents,
        IIpcResponseChannel channel,
        IpcRequest request,
        CancellationToken cancellationToken)
    {
        await foreach (var evt in startupEvents.Subscribe(cancellationToken).ConfigureAwait(false))
        {
            var payload = JsonSerializer.SerializeToElement(
                evt, LifecycleHandlersJsonContext.Default.DaemonStartupEvent);
            await channel.SendStreamEventAsync(
                request.CorrelationId, request.OpId,
                eventType: evt.Kind,
                payload, cancellationToken).ConfigureAwait(false);

            if (evt.State is CoreState.Ready or CoreState.Failed)
            {
                var finalPayload = JsonSerializer.SerializeToElement(
                    new DaemonStatusResponse(evt.State, evt.Diagnostic),
                    LifecycleHandlersJsonContext.Default.DaemonStatusResponse);
                await channel.SendResponseAsync(
                    request.CorrelationId, request.OpId,
                    finalPayload, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
    }
}
