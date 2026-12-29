// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Daemon.Sdk;
using Microsoft.AI.Foundry.Local;
using Microsoft.Extensions.Logging;

namespace Foundry.Daemon.Ipc;

/// <summary>
/// Routes incoming <see cref="IpcRequest"/>s to registered handler delegates,
/// applying the state-gated admit/reject matrix from
/// <see cref="IpcOpRegistry"/> as a pre-flight gate.
/// </summary>
/// <remarks>
/// <para>
/// Handlers are registered via <see cref="RegisterHandler"/> at startup
/// (typically by the daemon's DI bootstrap). Each handler receives:
/// <list type="bullet">
/// <item>The originating <see cref="IpcRequest"/> (carrying op id, args JSON, correlation id).</item>
/// <item>An <see cref="IIpcResponseChannel"/> for emitting progress / stream
/// events / final response.</item>
/// <item>A cancellation token tied to the connection lifetime.</item>
/// </list>
/// </para>
/// <para>
/// The dispatcher itself is stateless past handler registration —
/// per-request execution is fully driven by handler delegates.
/// </para>
/// </remarks>
public sealed class IpcDispatcher
{
    private readonly Dictionary<string, IpcHandler> _handlers = new(StringComparer.Ordinal);
    private readonly IDaemonStateProvider _stateProvider;
    private readonly ILogger<IpcDispatcher>? _logger;
    private Action? _activityCallback;

    public IpcDispatcher(IDaemonStateProvider stateProvider, ILogger<IpcDispatcher>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(stateProvider);
        _stateProvider = stateProvider;
        _logger = logger;
    }

    /// <summary>
    /// Installs (or clears, when <paramref name="callback"/> is <c>null</c>)
    /// a callback invoked once at the entry of every <see cref="DispatchAsync"/>.
    /// Used by the idle-timeout monitor to reset its inactivity timer without
    /// taking a hard reference to the dispatcher's internals. Replaces any
    /// previously registered callback — registration is idempotent.
    /// </summary>
    public void SetActivityCallback(Action? callback)
    {
        _activityCallback = callback;
    }

    /// <summary>
    /// Registers <paramref name="handler"/> for op id <paramref name="opId"/>.
    /// Throws if <paramref name="opId"/> is not declared in
    /// <see cref="IpcOpRegistry.KnownOps"/> (forces the matrix to stay in
    /// sync with the implementation set) or if a handler is already
    /// registered for the op.
    /// </summary>
    public void RegisterHandler(string opId, IpcHandler handler)
    {
        ArgumentException.ThrowIfNullOrEmpty(opId);
        ArgumentNullException.ThrowIfNull(handler);

        if (!IpcOpRegistry.KnownOps.ContainsKey(opId))
        {
            throw new InvalidOperationException(
                $"Cannot register handler for op '{opId}': op is not declared in IpcOpRegistry.KnownOps. " +
                "Add it to the registry (and its admit-state row) first.");
        }

        if (!_handlers.TryAdd(opId, handler))
        {
            throw new InvalidOperationException($"A handler is already registered for op '{opId}'.");
        }
    }

    /// <summary>
    /// Snapshot of registered op ids — useful for diagnostics and tests.
    /// </summary>
    public IReadOnlyCollection<string> RegisteredOps => _handlers.Keys;

    internal bool HasHandler(string opId) => _handlers.ContainsKey(opId);

    /// <summary>
    /// Verifies every <see cref="OpFamily.Lifecycle"/> op in
    /// <see cref="IpcOpRegistry.KnownOps"/> has a registered handler. Called
    /// from daemon startup wiring after handler registration so a missing
    /// lifecycle handler fails fast at boot rather than at first client
    /// dispatch. SDK-family ops are intentionally not required (they may
    /// remain unregistered when the SDK bootstrap is skipped);
    /// the dispatcher's per-request fallback already surfaces a clear error
    /// in that case.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// One or more lifecycle ops have no registered handler. Message lists
    /// every missing op id.
    /// </exception>
    public void EnsureLifecycleOpsHaveHandlers()
    {
        var missing = new List<string>();
        foreach (var (opId, descriptor) in IpcOpRegistry.KnownOps)
        {
            if (descriptor.Family == OpFamily.Lifecycle && !_handlers.ContainsKey(opId))
            {
                missing.Add(opId);
            }
        }
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Daemon dispatcher is missing handlers for required Lifecycle ops: " +
                string.Join(", ", missing) +
                ". Wire them in DefaultDaemonLifecycle (or the daemon's DI bootstrap) before invoking IpcServer.StartAsync.");
        }
    }

    /// <summary>
    /// Dispatches a single request. the admit/reject decision
    /// is made first; rejected requests turn into an <see cref="IpcError"/>
    /// (with the appropriate <see cref="IpcErrorKinds"/> classification),
    /// admitted requests are handed off to the registered handler. Handler
    /// exceptions are caught and surfaced as
    /// <see cref="IpcErrorKinds.OpHandlerFailed"/>.
    /// </summary>
    public async Task DispatchAsync(IpcRequest request, IIpcResponseChannel channel, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(channel);

        // Notify the activity callback (if any) before any state checks so the
        // idle-timeout monitor counts even rejected requests as activity —
        // matches the user-visible "the daemon got a request" intent.
        try
        {
            _activityCallback?.Invoke();
        }
        catch (Exception ex)
        {
            // A buggy activity callback must never poison normal dispatch —
            // log and swallow.
            _logger?.LogWarning(ex, "Activity callback threw; continuing dispatch.");
        }

        var state = _stateProvider.CurrentState;
        var decision = IpcOpRegistry.Decide(state, request.OpId);

        switch (decision)
        {
            case AdmitDecision.UnknownOp:
                await channel.SendErrorAsync(request.CorrelationId, request.OpId,
                    IpcErrorKinds.UnknownOp,
                    $"Unknown op '{request.OpId}'.",
                    JsonElementHelpers.NullElement,
                    cancellationToken).ConfigureAwait(false);
                return;

            case AdmitDecision.RejectNotReady:
                await channel.SendErrorAsync(request.CorrelationId, request.OpId,
                    IpcErrorKinds.DaemonNotReady,
                    BuildNotReadyMessage(state, request.OpId),
                    BuildStatePayload(state),
                    cancellationToken).ConfigureAwait(false);
                return;

            case AdmitDecision.RejectShuttingDown:
                await channel.SendErrorAsync(request.CorrelationId, request.OpId,
                    IpcErrorKinds.DaemonShuttingDown,
                    "Daemon is shutting down; only daemon.shutdown is accepted in this state.",
                    JsonElementHelpers.NullElement,
                    cancellationToken).ConfigureAwait(false);
                return;

            case AdmitDecision.RejectFailed:
                var diagnostic = _stateProvider.StartupFailureDiagnostic ?? "Daemon startup failed.";
                await channel.SendErrorAsync(request.CorrelationId, request.OpId,
                    IpcErrorKinds.DaemonStartupFailed,
                    diagnostic,
                    BuildDiagnosticPayload(diagnostic),
                    cancellationToken).ConfigureAwait(false);
                return;

            case AdmitDecision.Admit:
                if (!_handlers.TryGetValue(request.OpId, out var handler))
                {
                    // Op is in the registry but no handler is wired — this is
                    // a daemon misconfiguration, not a client problem. Surface
                    // a clear error rather than a silent drop.
                    await channel.SendErrorAsync(request.CorrelationId, request.OpId,
                        IpcErrorKinds.UnknownOp,
                        $"Op '{request.OpId}' is registered but has no handler bound.",
                        JsonElementHelpers.NullElement,
                        cancellationToken).ConfigureAwait(false);
                    return;
                }

                try
                {
                    await handler(request, channel, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Connection / request was cancelled — don't wrap; the
                    // outer connection handler tears down on cancellation.
                    throw;
                }
                catch (FoundryException ex)
                {
                    _logger?.LogError(ex, "Handler for op '{OpId}' failed with {ErrorCode}.",
                        request.OpId, ex.ErrorCode);
                    await SendClassifiedErrorAsync(
                        request,
                        channel,
                        ex,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (FoundryLocalException ex)
                {
                    var classified = SdkErrorMapping.ToException(ex, cancellationToken);
                    _logger?.LogError(ex, "SDK handler for op '{OpId}' failed with {ErrorCode}.",
                        request.OpId, classified.ErrorCode);
                    await SendClassifiedErrorAsync(
                        request,
                        channel,
                        classified,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Handler for op '{OpId}' threw.", request.OpId);
                    await channel.SendErrorAsync(request.CorrelationId, request.OpId,
                        IpcErrorKinds.OpHandlerFailed,
                        ex.Message,
                        JsonElementHelpers.NullElement,
                        cancellationToken).ConfigureAwait(false);
                }
                return;
        }
    }

    private static Task SendClassifiedErrorAsync(
        IpcRequest request,
        IIpcResponseChannel channel,
        FoundryException exception,
        CancellationToken cancellationToken)
    {
        var errorKind = ToHandlerErrorKind(exception);
        var hint = errorKind == IpcErrorKinds.InternalError
            && exception.ErrorCode == ErrorCode.ServerError
            && exception.Hint == new ServerException(string.Empty).Hint
            || exception is DaemonUnreachableException
            && exception.Hint == new DaemonUnreachableException(string.Empty).Hint
                ? null
                : exception.Hint;
        return channel.SendErrorAsync(
            request.CorrelationId,
            request.OpId,
            errorKind,
            exception.Message,
            JsonSerializer.SerializeToElement(
                new IpcErrorPayload(hint),
                IpcJsonContext.Default.IpcErrorPayload),
            cancellationToken);
    }

    private static string ToHandlerErrorKind(FoundryException exception)
    {
        if (exception.ErrorCode != ErrorCode.ServerError || IsDaemonHealthFailure(exception))
        {
            return IpcErrorMapping.ToErrorKind(exception.ErrorCode);
        }

        return IpcErrorKinds.InternalError;
    }

    private static bool IsDaemonHealthFailure(FoundryException exception) =>
        exception is DaemonNotReadyException
            or DaemonShuttingDownException
            or DaemonStartupFailedException
            or DaemonProtocolVersionMismatchException
            or DaemonUnreachableException
            or ServerException { IsDaemonHealthFailure: true };

    private static string BuildNotReadyMessage(DaemonState state, string opId) => state switch
    {
        DaemonState.Bootstrap => $"Daemon is in Bootstrap; op '{opId}' is not yet accepted.",
        DaemonState.Initializing => $"Daemon is initializing; op '{opId}' will be accepted once Ready.",
        _ => $"Daemon state '{state}' does not permit op '{opId}'.",
    };

    private static JsonElement BuildStatePayload(DaemonState state)
    {
        var token = state switch
        {
            DaemonState.Bootstrap => "bootstrap",
            DaemonState.Initializing => "initializing",
            DaemonState.Ready => "ready",
            DaemonState.Stopping => "stopping",
            DaemonState.Failed => "failed",
            _ => "unknown",
        };
        using var doc = JsonDocument.Parse($"{{\"state\":\"{token}\"}}");
        return doc.RootElement.Clone();
    }

    private static JsonElement BuildDiagnosticPayload(string diagnostic)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new DiagnosticPayload(diagnostic),
            DaemonDispatcherJsonContext.Default.DiagnosticPayload);
        using var doc = JsonDocument.Parse(bytes);
        return doc.RootElement.Clone();
    }
}

/// <summary>
/// Server-side per-op handler delegate. Receives the originating request,
/// a response channel, and a cancellation token. Implementations may emit
/// any number of progress / stream-event messages before sending exactly
/// one terminating response (or letting the dispatcher convert a thrown
/// exception into an <see cref="IpcError"/>).
/// </summary>
public delegate Task IpcHandler(IpcRequest request, IIpcResponseChannel channel, CancellationToken cancellationToken);
