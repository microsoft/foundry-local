// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Daemon.Lifecycle;

/// <summary>
/// Thread-safe state machine for the <see cref="DaemonState"/>
/// progression. Owns the <em>single</em> authoritative state value the rest of
/// the daemon and <c>IpcDispatcher</c> read to gate behaviour.
/// </summary>
/// <remarks>
/// <para>
/// Legal transitions (any other pair throws <see cref="InvalidOperationException"/>):
/// </para>
/// <list type="bullet">
///   <item><c>Bootstrap → Initializing | Stopping | Failed</c></item>
///   <item><c>Initializing → Ready | Stopping | Failed</c></item>
///   <item><c>Ready → Stopping | Failed</c></item>
///   <item><c>Stopping → Failed</c> (only — Stopping otherwise terminates with process exit)</item>
///   <item><c>Failed → (none — terminal)</c></item>
/// </list>
/// <para>
/// Self-transitions are disallowed; callers must check <see cref="Current"/>
/// or use <see cref="TryTransition"/> if a no-op is acceptable.
/// </para>
/// </remarks>
internal sealed class DaemonStateMachine
{
    private readonly object _gate = new();
    private DaemonState _state;
    private StartupFailure? _failure;

    public DaemonStateMachine() : this(DaemonState.Bootstrap) { }

    /// <summary>
    /// Test-only constructor that seeds the machine in an arbitrary state so
    /// negative-path transitions can be exercised without driving the legal
    /// progression first.
    /// </summary>
    internal DaemonStateMachine(DaemonState initial)
    {
        _state = initial;
    }

    /// <summary>Current state. Reads are atomic via the internal gate.</summary>
    public DaemonState Current
    {
        get { lock (_gate) { return _state; } }
    }

    /// <summary>
    /// Diagnostic captured when the machine transitioned to <see cref="DaemonState.Failed"/>,
    /// or <see langword="null"/> if it never failed (or successfully reset).
    /// </summary>
    public StartupFailure? FailureDiagnostic
    {
        get { lock (_gate) { return _failure; } }
    }

    /// <summary>
    /// Raised after every successful transition. Subscribers run synchronously
    /// outside the gate; do not perform blocking work here.
    /// </summary>
    public event EventHandler<DaemonStateChangedEventArgs>? StateChanged;

    /// <summary>
    /// Transitions to <paramref name="target"/>. Throws
    /// <see cref="InvalidOperationException"/> for illegal transitions
    /// (including self-transitions and any move out of <see cref="DaemonState.Failed"/>).
    /// </summary>
    public void Transition(DaemonState target)
    {
        if (target == DaemonState.Failed)
        {
            throw new InvalidOperationException(
                "Use TransitionToFailed(diagnostic) to enter the Failed state so the diagnostic is retained.");
        }

        DaemonState from;
        lock (_gate)
        {
            if (!IsLegal(_state, target))
            {
                throw new InvalidOperationException(
                    $"Illegal daemon state transition: {_state} -> {target}.");
            }
            from = _state;
            _state = target;
        }
        StateChanged?.Invoke(this, new DaemonStateChangedEventArgs(from, target));
    }

    /// <summary>
    /// Like <see cref="Transition"/> but returns <see langword="false"/> for
    /// illegal transitions instead of throwing. Useful for idempotent shutdown
    /// paths that may be invoked from any pre-terminal state.
    /// </summary>
    public bool TryTransition(DaemonState target)
    {
        if (target == DaemonState.Failed) return false;

        DaemonState from;
        lock (_gate)
        {
            if (!IsLegal(_state, target)) return false;
            from = _state;
            _state = target;
        }
        StateChanged?.Invoke(this, new DaemonStateChangedEventArgs(from, target));
        return true;
    }

    /// <summary>
    /// Transitions to <see cref="DaemonState.Failed"/> and stores
    /// <paramref name="diagnostic"/> for later replay. Throws if Failed is
    /// not a legal target from the current state.
    /// </summary>
    public void TransitionToFailed(StartupFailure diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);

        DaemonState from;
        lock (_gate)
        {
            if (!IsLegal(_state, DaemonState.Failed))
            {
                throw new InvalidOperationException(
                    $"Illegal daemon state transition: {_state} -> Failed.");
            }
            from = _state;
            _state = DaemonState.Failed;
            _failure = diagnostic;
        }
        StateChanged?.Invoke(this, new DaemonStateChangedEventArgs(from, DaemonState.Failed));
    }

    private static bool IsLegal(DaemonState from, DaemonState to) => (from, to) switch
    {
        (DaemonState.Bootstrap, DaemonState.Initializing) => true,
        (DaemonState.Bootstrap, DaemonState.Stopping) => true,
        (DaemonState.Bootstrap, DaemonState.Failed) => true,
        (DaemonState.Initializing, DaemonState.Ready) => true,
        (DaemonState.Initializing, DaemonState.Stopping) => true,
        (DaemonState.Initializing, DaemonState.Failed) => true,
        (DaemonState.Ready, DaemonState.Stopping) => true,
        (DaemonState.Ready, DaemonState.Failed) => true,
        (DaemonState.Stopping, DaemonState.Failed) => true,
        _ => false,
    };
}

/// <summary>Event payload for <see cref="DaemonStateMachine.StateChanged"/>.</summary>
internal sealed class DaemonStateChangedEventArgs : EventArgs
{
    public DaemonStateChangedEventArgs(DaemonState from, DaemonState to)
    {
        From = from;
        To = to;
    }

    public DaemonState From { get; }
    public DaemonState To { get; }
}
