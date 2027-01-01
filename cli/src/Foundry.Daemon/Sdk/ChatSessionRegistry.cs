// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundry.Daemon.Sdk;

internal sealed class ChatSessionRegistry : IAsyncDisposable
{
    private readonly IChatService _chatService;
    private const int SessionLimit = 64;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(15);
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly PeriodicTimer _cleanupTimer;
    private readonly Task _cleanupTask;
    private readonly Dictionary<string, Entry> _sessions = new(StringComparer.Ordinal);
    // Acquisitions hold this only while entering the registry; unload holds it through catalog unload.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _modelGates =
        new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _disposeSync = new();
    private TaskCompletionSource? _modelGateOperationsDrained;
    private Task? _disposeTask;
    private int _activeModelGateOperations;
    private volatile bool _disposed;

    public ChatSessionRegistry(IChatService chatService, TimeProvider? timeProvider = null, ILogger? logger = null)
    {
        _chatService = chatService ?? throw new ArgumentNullException(nameof(chatService));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
        _cleanupTimer = new PeriodicTimer(TimeSpan.FromMinutes(1), _timeProvider);
        _cleanupTask = CleanupLoopAsync();
    }

    internal int ModelGateCount => _modelGates.Count;

    public Task<ChatSessionOperation> AcquireAsync(
        string sessionId, string aliasOrId, string modelId, CancellationToken cancellationToken = default) =>
        AcquireAsync(sessionId, aliasOrId, modelId, allowCreate: true, cancellationToken);

    public Task<ChatSessionOperation> AcquireAsync(
        string sessionId,
        string aliasOrId,
        string modelId,
        bool allowCreate,
        CancellationToken cancellationToken = default) =>
        AcquireAsync(sessionId, aliasOrId, modelId, allowCreate,
            ct => _chatService.CreateSessionAsync(aliasOrId, ct), cancellationToken);

    internal async Task<ChatSessionOperation> AcquireAsync(
        string sessionId,
        string aliasOrId,
        string modelId,
        bool allowCreate,
        Func<CancellationToken, Task<IChatSession>> createSessionAsync,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentNullException.ThrowIfNull(createSessionAsync);
        if (_cleanupTask.IsFaulted)
        {
            await _cleanupTask.ConfigureAwait(false);
        }
        var modelGate = await RegisterModelGateOperationAsync(modelId, cancellationToken).ConfigureAwait(false);
        Entry entry;
        var create = false;
        try
        {
            await modelGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (!_sessions.TryGetValue(sessionId, out entry!))
                    {
                        if (!allowCreate)
                        {
                            throw new InvalidOperationException("Chat session expired or was closed. Reset the session before continuing.");
                        }
                        if (_sessions.Count >= SessionLimit)
                        {
                            throw new InvalidOperationException($"Chat session limit ({SessionLimit}) reached. Close a session or wait for idle cleanup.");
                        }
                        // Reserve capacity before loading, without blocking other models.
                        entry = new(sessionId, aliasOrId, modelId);
                        _sessions.Add(sessionId, entry);
                        create = true;
                    }
                    else if (!string.Equals(entry.AliasOrId, aliasOrId, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            $"Chat session '{sessionId}' is already bound to a different model.");
                    }
                    ThrowIfClosing(entry);
                    entry.ActiveOperations++;
                }
                finally
                {
                    _gate.Release();
                }
                if (create)
                {
                    try
                    {
                        entry.Session = await createSessionAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch
                    {
                        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                        try
                        {
                            entry.Closing = true;
                            RemoveEntry(entry);
                            entry.ActiveOperations--;
                        }
                        finally
                        {
                            _gate.Release();
                        }
                        throw;
                    }
                    finally
                    {
                        entry.Created.TrySetResult();
                    }
                }
            }
            finally
            {
                modelGate.Release();
            }
        }
        finally
        {
            await CompleteModelGateOperationAsync().ConfigureAwait(false);
        }

        var acquired = false;
        try
        {
            await entry.OperationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            acquired = true;
            ThrowIfClosing(entry);
            var session = entry.Session ?? throw new InvalidOperationException("Chat session creation did not complete.");
            return new(session, () => ReleaseOperationAsync(entry, releaseGate: true));
        }
        catch
        {
            await ReleaseOperationAsync(entry, acquired).ConfigureAwait(false);
            throw;
        }
    }

    public Task CloseAsync(string sessionId, CancellationToken cancellationToken) =>
        CloseAsync(sessionId, waitForCleanup: true, cancellationToken);

    public Task CloseAsync(string sessionId, bool waitForCleanup, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return CloseAsync(entry => entry.SessionId == sessionId,
            markDisposed: false, waitForCleanup, cancellationToken);
    }

    public async Task CloseModelAsync(
        string modelId,
        Func<CancellationToken, Task> unloadAsync,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentNullException.ThrowIfNull(unloadAsync);
        var modelGate = await RegisterModelGateOperationAsync(modelId, cancellationToken).ConfigureAwait(false);
        try
        {
            await modelGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await CloseAsync(entry => string.Equals(entry.ModelId, modelId, StringComparison.Ordinal),
                    markDisposed: false, waitForCleanup: true, cancellationToken).ConfigureAwait(false);
                await unloadAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                modelGate.Release();
            }
        }
        finally
        {
            await CompleteModelGateOperationAsync().ConfigureAwait(false);
        }
    }

    public async Task CloseAllAsync(CancellationToken cancellationToken)
    {
        await CloseAsync(_ => true, markDisposed: true, waitForCleanup: true, cancellationToken).ConfigureAwait(false);
        await _cleanupTask.ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeSync)
        {
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task CloseAsync(
        Func<Entry, bool> predicate,
        bool markDisposed,
        bool waitForCleanup,
        CancellationToken cancellationToken)
    {
        List<(Entry Entry, bool Owner)> matching;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (markDisposed)
            {
                _disposed = true;
                _cleanupTimer.Dispose();
            }
            matching = _sessions.Values.Where(predicate).Select(entry =>
            {
                var owner = !entry.Closing;
                entry.Closing = true;
                return (entry, owner);
            }).ToList();
        }
        finally
        {
            _gate.Release();
        }
        if (waitForCleanup)
        {
            await Task.WhenAll(matching.Select(pair =>
                CloseEntryAsync(pair.Entry, pair.Owner))).ConfigureAwait(false);
        }
        else
        {
            foreach (var pair in matching.Where(pair => pair.Owner))
            {
                // Native disposal can block synchronously; the closing entry remains owned by the registry.
                _ = Task.Run(() => CloseInBackgroundAsync(pair.Entry), CancellationToken.None);
            }
        }
    }

    private async Task CloseInBackgroundAsync(Entry entry)
    {
        try
        {
            await CloseEntryAsync(entry, owner: true).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Background cleanup failed for chat session {SessionId}.", entry.SessionId);
        }
    }

    private async Task<SemaphoreSlim> RegisterModelGateOperationAsync(
        string modelId,
        CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var modelGate = _modelGates.GetOrAdd(modelId, static _ => new(1, 1));
            _activeModelGateOperations++;
            return modelGate;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task CompleteModelGateOperationAsync()
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            _activeModelGateOperations--;
            if (_activeModelGateOperations == 0)
            {
                _modelGateOperationsDrained?.TrySetResult();
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task DisposeCoreAsync()
    {
        try
        {
            await CloseAsync(_ => true, markDisposed: true, waitForCleanup: true, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await _cleanupTask.ConfigureAwait(false);
            }
            finally
            {
                await DisposeModelGatesAsync().ConfigureAwait(false);
            }
        }
    }

    internal Task CleanupIdleSessionsAsync(CancellationToken cancellationToken = default) =>
        CloseAsync(entry => !entry.Closing && entry.ActiveOperations == 0 &&
            _timeProvider.GetElapsedTime(entry.LastUsed) >= IdleTimeout,
            markDisposed: false, waitForCleanup: true, cancellationToken);

    private async Task CleanupLoopAsync()
    {
        try
        {
            while (await _cleanupTimer.WaitForNextTickAsync().ConfigureAwait(false))
            {
                await CleanupIdleSessionsAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            // Stop admitting sessions if native cleanup fails; disposal also observes this failure.
            _logger.LogError(ex, "Chat session idle cleanup failed.");
            throw;
        }
    }

    private async ValueTask ReleaseOperationAsync(Entry entry, bool releaseGate)
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            entry.ActiveOperations--;
            entry.LastUsed = _timeProvider.GetTimestamp();
        }
        finally
        {
            _gate.Release();
            if (releaseGate)
            {
                entry.OperationGate.Release();
            }
        }
    }

    private async Task DisposeModelGatesAsync()
    {
        Task modelGateOperationsDrained;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_activeModelGateOperations == 0)
            {
                modelGateOperationsDrained = Task.CompletedTask;
            }
            else
            {
                _modelGateOperationsDrained ??=
                    new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                modelGateOperationsDrained = _modelGateOperationsDrained.Task;
            }
        }
        finally
        {
            _gate.Release();
        }

        await modelGateOperationsDrained.ConfigureAwait(false);

        SemaphoreSlim[] modelGates;
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            modelGates = _modelGates.Values.ToArray();
            _modelGates.Clear();
        }
        finally
        {
            _gate.Release();
        }

        foreach (var modelGate in modelGates)
        {
            modelGate.Dispose();
        }
    }

    private async Task CloseEntryAsync(Entry entry, bool owner)
    {
        if (!owner)
        {
            await entry.Closed.Task.ConfigureAwait(false);
            return;
        }
        await entry.Created.Task.ConfigureAwait(false);
        await entry.OperationGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        Exception? failure = null;
        try
        {
            if (entry.Session is not null)
            {
                var started = _timeProvider.GetTimestamp();
                _logger.LogDebug("Disposing native chat session {SessionId}.", entry.SessionId);
                await entry.Session.DisposeAsync().ConfigureAwait(false);
                _logger.LogDebug("Native chat session {SessionId} disposed in {ElapsedMs} ms.",
                    entry.SessionId, _timeProvider.GetElapsedTime(started).TotalMilliseconds);
            }
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            RemoveEntry(entry);
            _gate.Release();
            entry.OperationGate.Release();
            if (failure is null)
            {
                entry.Closed.TrySetResult();
            }
            else
            {
                entry.Closed.TrySetException(failure);
            }
        }
        await entry.Closed.Task.ConfigureAwait(false);
    }

    private void RemoveEntry(Entry entry)
    {
        if (_sessions.TryGetValue(entry.SessionId, out var current) && ReferenceEquals(current, entry))
        {
            _sessions.Remove(entry.SessionId);
        }
    }

    private void ThrowIfClosing(Entry entry)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (entry.Closing)
        {
            throw new InvalidOperationException($"Chat session '{entry.SessionId}' is closing.");
        }
    }

    internal sealed class ChatSessionOperation(IChatSession session, Func<ValueTask> release) : IAsyncDisposable
    {
        private int _disposed;

        public IChatSession Session => session;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                return release();
            }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Entry(string sessionId, string aliasOrId, string modelId)
    {
        public string SessionId { get; } = sessionId;
        public string AliasOrId { get; } = aliasOrId;
        public string ModelId { get; } = modelId;
        public IChatSession? Session { get; set; }
        public TaskCompletionSource Created { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public SemaphoreSlim OperationGate { get; } = new(1, 1);
        public TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ActiveOperations;
        public long LastUsed;
        public volatile bool Closing;
    }
}
