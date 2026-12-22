// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Chat;

/// <summary>
/// Owns Ctrl+C for one interactive invocation. Console cancellation targets the
/// active operation when one is registered, or the session while it is idle.
/// Parent cancellation always terminates the session.
/// </summary>
internal sealed class InteractiveConsoleCancellationScope : IDisposable
{
    private readonly object _sync = new();
    private readonly CancellationTokenSource _sessionCancellation;
    private readonly ConsoleCancelEventHandler _handler;
    private CancellationTokenSource? _activeOperationCancellation;
    private bool _disposed;

    public InteractiveConsoleCancellationScope(CancellationToken parentCancellationToken)
    {
        _handler = OnConsoleCancel;
        _sessionCancellation = CancellationTokenSource.CreateLinkedTokenSource(parentCancellationToken);
        Console.CancelKeyPress += _handler;
    }

    public CancellationToken Token => _sessionCancellation.Token;

    public IDisposable RegisterActiveOperation(CancellationTokenSource operationCancellation)
    {
        ArgumentNullException.ThrowIfNull(operationCancellation);
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _activeOperationCancellation = operationCancellation;
        }

        return new DelegateDisposable(() => ClearActiveOperation(operationCancellation));
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _activeOperationCancellation = null;
        }

        Console.CancelKeyPress -= _handler;
        _sessionCancellation.Dispose();
    }

    private void OnConsoleCancel(object? sender, ConsoleCancelEventArgs e)
    {
        e.Cancel = true;
        CancelActiveOperationOrSession();
    }

    private void ClearActiveOperation(CancellationTokenSource operationCancellation)
    {
        lock (_sync)
        {
            if (ReferenceEquals(_activeOperationCancellation, operationCancellation))
            {
                _activeOperationCancellation = null;
            }
        }
    }

    private void CancelActiveOperationOrSession()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            // Keep the lock while cancelling so active-operation deregistration
            // cannot race with CancellationTokenSource.Dispose().
            if (_activeOperationCancellation is not null)
            {
                _activeOperationCancellation.Cancel();
                return;
            }

            _sessionCancellation.Cancel();
        }
    }

    private sealed class DelegateDisposable : IDisposable
    {
        private readonly Action _dispose;
        private bool _disposed;

        public DelegateDisposable(Action dispose)
        {
            ArgumentNullException.ThrowIfNull(dispose);
            _dispose = dispose;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _dispose();
        }
    }
}
