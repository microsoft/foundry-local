// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Foundry.Core.Daemon.Ipc.Contracts;
using CoreState = Foundry.Core.Errors.DaemonState;
using LifecycleState = Foundry.Daemon.Lifecycle.DaemonState;
using LifecycleStateMachine = Foundry.Daemon.Lifecycle.DaemonStateMachine;

namespace Foundry.Daemon.Composition;

internal sealed class StartupEventHub : IProgress<DaemonStartupEvent>, IDisposable
{
    private readonly LifecycleStateMachine _state;
    private readonly ConcurrentDictionary<int, Channel<DaemonStartupEvent>> _subscribers = new();
    private int _nextId;
    private int _disposed;

    public StartupEventHub(LifecycleStateMachine state)
    {
        ArgumentNullException.ThrowIfNull(state);
        _state = state;
        _state.StateChanged += OnStateChanged;
    }

    public void Report(DaemonStartupEvent value) => Publish(value);

    public async IAsyncEnumerable<DaemonStartupEvent> Subscribe(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) == 1, this);

        var channel = Channel.CreateUnbounded<DaemonStartupEvent>();
        var id = Interlocked.Increment(ref _nextId);
        _subscribers[id] = channel;
        channel.Writer.TryWrite(CreateStateEvent(_state.Current));

        using var registration = cancellationToken.Register(static state =>
        {
            var writer = (ChannelWriter<DaemonStartupEvent>)state!;
            writer.TryComplete();
        }, channel.Writer);

        try
        {
            await foreach (var evt in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return evt;
            }
        }
        finally
        {
            _subscribers.TryRemove(id, out _);
            channel.Writer.TryComplete();
        }
    }

    private void Publish(DaemonStartupEvent evt)
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            return;
        }

        foreach (var subscriber in _subscribers.Values)
        {
            subscriber.Writer.TryWrite(evt);
        }
    }

    private void OnStateChanged(object? sender, Lifecycle.DaemonStateChangedEventArgs e)
        => Publish(CreateStateEvent(e.To));

    private DaemonStartupEvent CreateStateEvent(LifecycleState state)
    {
        var wire = DaemonStateMap.ToWire(state);
        return new DaemonStartupEvent
        {
            Kind = "state",
            State = wire,
            Diagnostic = wire == CoreState.Failed ? _state.FailureDiagnostic?.ToString() : null,
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        _state.StateChanged -= OnStateChanged;
        foreach (var subscriber in _subscribers.Values)
        {
            subscriber.Writer.TryComplete();
        }
        _subscribers.Clear();
    }
}
