// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Daemon.Lifecycle;

namespace Foundry.Daemon.Tests.Lifecycle;

/// <summary>
/// Exhaustive transition tests for <see cref="DaemonStateMachine"/>.
/// </summary>
public class DaemonStateMachineTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Initial_State_Is_Bootstrap()
    {
        var sm = new DaemonStateMachine();

        Assert.Equal(DaemonState.Bootstrap, sm.Current);
        Assert.Null(sm.FailureDiagnostic);
    }

    [Theory]
    [InlineData(DaemonState.Bootstrap, DaemonState.Initializing)]
    [InlineData(DaemonState.Bootstrap, DaemonState.Stopping)]
    [InlineData(DaemonState.Initializing, DaemonState.Ready)]
    [InlineData(DaemonState.Initializing, DaemonState.Stopping)]
    [InlineData(DaemonState.Ready, DaemonState.Stopping)]
    [Trait("Category", "Unit")]
    public void Transition_LegalEdges_Succeed(DaemonState from, DaemonState to)
    {
        var sm = new DaemonStateMachine(from);

        sm.Transition(to);

        Assert.Equal(to, sm.Current);
    }

    [Theory]
    // self-transitions are disallowed for every state
    [InlineData(DaemonState.Bootstrap, DaemonState.Bootstrap)]
    [InlineData(DaemonState.Initializing, DaemonState.Initializing)]
    [InlineData(DaemonState.Ready, DaemonState.Ready)]
    [InlineData(DaemonState.Stopping, DaemonState.Stopping)]
    // can't skip Initializing
    [InlineData(DaemonState.Bootstrap, DaemonState.Ready)]
    // can't go backward
    [InlineData(DaemonState.Initializing, DaemonState.Bootstrap)]
    [InlineData(DaemonState.Ready, DaemonState.Bootstrap)]
    [InlineData(DaemonState.Ready, DaemonState.Initializing)]
    [InlineData(DaemonState.Stopping, DaemonState.Bootstrap)]
    [InlineData(DaemonState.Stopping, DaemonState.Initializing)]
    [InlineData(DaemonState.Stopping, DaemonState.Ready)]
    [Trait("Category", "Unit")]
    public void Transition_IllegalEdges_Throw(DaemonState from, DaemonState to)
    {
        var sm = new DaemonStateMachine(from);

        Assert.Throws<InvalidOperationException>(() => sm.Transition(to));
        Assert.Equal(from, sm.Current);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Transition_To_Failed_Direct_Is_Disallowed_PointsToHelper()
    {
        var sm = new DaemonStateMachine();

        var ex = Assert.Throws<InvalidOperationException>(() => sm.Transition(DaemonState.Failed));
        Assert.Contains("TransitionToFailed", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(DaemonState.Bootstrap)]
    [InlineData(DaemonState.Initializing)]
    [InlineData(DaemonState.Ready)]
    [InlineData(DaemonState.Stopping)]
    [Trait("Category", "Unit")]
    public void TransitionToFailed_From_AnyNonTerminal_Succeeds(DaemonState from)
    {
        var sm = new DaemonStateMachine(from);
        var diag = new StartupFailure("ipc.bind", "boom", "System.IO.IOException", null);

        sm.TransitionToFailed(diag);

        Assert.Equal(DaemonState.Failed, sm.Current);
        Assert.Same(diag, sm.FailureDiagnostic);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Failed_Is_Terminal_AllOutboundTransitionsThrow()
    {
        var sm = new DaemonStateMachine(DaemonState.Failed);

        foreach (var target in new[] { DaemonState.Bootstrap, DaemonState.Initializing, DaemonState.Ready, DaemonState.Stopping })
        {
            Assert.Throws<InvalidOperationException>(() => sm.Transition(target));
        }

        Assert.Throws<InvalidOperationException>(
            () => sm.TransitionToFailed(new StartupFailure("x", "y", "z", null)));

        Assert.Equal(DaemonState.Failed, sm.Current);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryTransition_ReturnsFalse_ForIllegalEdge()
    {
        var sm = new DaemonStateMachine(DaemonState.Bootstrap);

        Assert.False(sm.TryTransition(DaemonState.Ready));
        Assert.False(sm.TryTransition(DaemonState.Failed));     // helper-only
        Assert.False(sm.TryTransition(DaemonState.Bootstrap));  // self
        Assert.Equal(DaemonState.Bootstrap, sm.Current);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryTransition_ReturnsTrue_ForLegalEdge()
    {
        var sm = new DaemonStateMachine(DaemonState.Ready);

        Assert.True(sm.TryTransition(DaemonState.Stopping));
        Assert.Equal(DaemonState.Stopping, sm.Current);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void StateChanged_Event_FiresOnce_WithFromAndTo()
    {
        var sm = new DaemonStateMachine();
        var events = new List<(DaemonState from, DaemonState to)>();
        sm.StateChanged += (_, args) => events.Add((args.From, args.To));

        sm.Transition(DaemonState.Initializing);
        sm.Transition(DaemonState.Ready);

        Assert.Equal(2, events.Count);
        Assert.Equal((DaemonState.Bootstrap, DaemonState.Initializing), events[0]);
        Assert.Equal((DaemonState.Initializing, DaemonState.Ready), events[1]);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void StateChanged_Event_FiresOnce_OnTransitionToFailed()
    {
        var sm = new DaemonStateMachine();
        var captured = new List<DaemonStateChangedEventArgs>();
        sm.StateChanged += (_, args) => captured.Add(args);

        sm.TransitionToFailed(new StartupFailure("x", "y", "z", null));

        var ev = Assert.Single(captured);
        Assert.Equal(DaemonState.Bootstrap, ev.From);
        Assert.Equal(DaemonState.Failed, ev.To);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TransitionToFailed_NullDiagnostic_Throws()
    {
        var sm = new DaemonStateMachine();

        Assert.Throws<ArgumentNullException>(() => sm.TransitionToFailed(null!));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Concurrent_Transitions_OnlyOneSucceeds()
    {
        var sm = new DaemonStateMachine();
        var attempts = Enumerable.Range(0, 64)
            .Select(_ => Task.Run(() =>
            {
                try { sm.Transition(DaemonState.Initializing); return true; }
                catch (InvalidOperationException) { return false; }
            }))
            .ToArray();

        var results = await Task.WhenAll(attempts);

        Assert.Equal(1, results.Count(r => r));
        Assert.Equal(DaemonState.Initializing, sm.Current);
    }
}
