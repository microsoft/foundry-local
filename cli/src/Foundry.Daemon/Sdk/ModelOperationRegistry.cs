// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using Foundry.Core.Errors;

namespace Foundry.Daemon.Sdk;

internal sealed class ModelOperationRegistry : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _modelGates =
        new(StringComparer.Ordinal);
    private readonly Dictionary<long, Entry> _operations = [];
    private readonly Dictionary<string, ServerException> _cleanupFailures = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _stateGate = new(1, 1);
    private readonly object _disposeSync = new();
    private Task? _disposeTask;
    private long _nextOperationId;
    private bool _stopping;

    public Task<Registration> RegisterAsync(
        string modelId,
        CancellationToken cancellationToken) =>
        RegisterCoreAsync(modelId, closeAsync: null, cancellationToken);

    public Task<Registration> RegisterLiveAsync(
        string modelId,
        Func<CancellationToken, Task> closeAsync,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(closeAsync);
        return RegisterCoreAsync(modelId, closeAsync, cancellationToken);
    }

    private async Task<Registration> RegisterCoreAsync(
        string modelId,
        Func<CancellationToken, Task>? closeAsync,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        var modelGate = _modelGates.GetOrAdd(modelId, static _ => new(1, 1));
        await modelGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(_stopping, this);
                ThrowIfCleanupFailed(modelId);
                var operationId = ++_nextOperationId;
                var entry = new Entry(modelId, closeAsync);
                _operations.Add(operationId, entry);
                return new Registration(failure => CompleteAsync(operationId, entry, failure));
            }
            finally
            {
                _stateGate.Release();
            }
        }
        finally
        {
            modelGate.Release();
        }
    }

    public async Task CloseModelAsync(
        string modelId,
        Func<CancellationToken, Task> unloadAsync,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentNullException.ThrowIfNull(unloadAsync);
        var modelGate = _modelGates.GetOrAdd(modelId, static _ => new(1, 1));
        await modelGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Entry[] matching;
            await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ThrowIfCleanupFailed(modelId);
                matching = _operations.Values
                    .Where(entry => string.Equals(entry.ModelId, modelId, StringComparison.Ordinal))
                    .ToArray();
            }
            finally
            {
                _stateGate.Release();
            }

            await Task.WhenAll(
                matching.Select(entry => entry.DrainAsync(cancellationToken))).ConfigureAwait(false);
            await unloadAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            modelGate.Release();
        }
    }

    public async Task BeginShutdownAsync(CancellationToken cancellationToken)
    {
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _stopping = true;
        }
        finally
        {
            _stateGate.Release();
        }
    }

    public async Task DrainAllAsync(CancellationToken cancellationToken)
    {
        Entry[] active;
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            active = _operations.Values.ToArray();
        }
        finally
        {
            _stateGate.Release();
        }

        await Task.WhenAll(
            active.Select(entry => entry.DrainAsync(cancellationToken))).ConfigureAwait(false);
        await _stateGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_cleanupFailures.Count > 0)
            {
                throw _cleanupFailures.Values.First();
            }
        }
        finally
        {
            _stateGate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeSync)
        {
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        await BeginShutdownAsync(CancellationToken.None).ConfigureAwait(false);
        await DrainAllAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private void ThrowIfCleanupFailed(string modelId)
    {
        if (_cleanupFailures.TryGetValue(modelId, out var failure))
        {
            throw failure;
        }
    }

    private async ValueTask CompleteAsync(long operationId, Entry entry, Exception? cleanupFailure)
    {
        await _stateGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (cleanupFailure is not null)
            {
                _cleanupFailures.TryAdd(entry.ModelId, new ServerException(
                    $"Native cleanup for model '{entry.ModelId}' could not be confirmed.",
                    "Restart the daemon before retrying. If graceful shutdown fails, terminate its process.",
                    cleanupFailure));
            }
            _operations.Remove(operationId);
            entry.Completed.TrySetResult();
        }
        finally
        {
            _stateGate.Release();
        }
    }

    private sealed class Entry(
        string modelId,
        Func<CancellationToken, Task>? closeAsync)
    {
        private readonly object _closeSync = new();
        private Task? _closeTask;

        public string ModelId { get; } = modelId;
        public TaskCompletionSource Completed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task DrainAsync(CancellationToken cancellationToken)
        {
            var closeTask = GetOrStartCloseTask();
            return closeTask is null
                ? Completed.Task.WaitAsync(cancellationToken)
                : DrainLiveAsync(closeTask, cancellationToken);
        }

        private Task? GetOrStartCloseTask()
        {
            if (closeAsync is null)
            {
                return null;
            }

            lock (_closeSync)
            {
                return _closeTask ??= CloseAsync();
            }
        }

        private async Task CloseAsync()
        {
            await closeAsync!(CancellationToken.None).ConfigureAwait(false);
        }

        private async Task DrainLiveAsync(Task closeTask, CancellationToken cancellationToken)
        {
            await closeTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            await Completed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    internal sealed class Registration(Func<Exception?, ValueTask> unregister) : IAsyncDisposable
    {
        private int _disposed;

        public ValueTask DisposeAsync() =>
            Interlocked.Exchange(ref _disposed, 1) == 0
                ? unregister(null)
                : ValueTask.CompletedTask;

        public ValueTask FailCleanupAsync(Exception failure)
        {
            ArgumentNullException.ThrowIfNull(failure);
            return Interlocked.Exchange(ref _disposed, 1) == 0
                ? unregister(failure)
                : ValueTask.CompletedTask;
        }
    }
}
