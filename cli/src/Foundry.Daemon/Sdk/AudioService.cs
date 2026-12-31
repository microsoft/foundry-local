// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Daemon.Sdk;

/// <summary>
/// Daemon-side <see cref="IAudioService"/>. Tracks active live sessions in
/// an in-memory registry so the IPC handlers can forward
/// <c>audio.live.append</c>, <c>audio.live.stop</c>, and
/// <c>audio.live.events</c> requests from independent connections to the
/// session that owns the SDK live transcription state.
/// </summary>
/// <remarks>
/// The session registry is keyed by an opaque server-assigned id (a Guid in
/// "n" form). Sessions remove themselves from the registry on dispose, so
/// stopping a session is idempotent and a hung client connection cannot
/// leak SDK state past the session's own dispose path.
/// </remarks>
internal sealed class AudioService : IAudioService, IAsyncDisposable
{
    private readonly IAudioBackend _backend;
    private readonly ModelOperationRegistry _audioSessions = new();
    private readonly ConcurrentDictionary<string, LiveSession> _sessions = new(StringComparer.Ordinal);
    // Probing live support requires opening (and immediately tearing down)
    // a real SDK session, which is expensive. Cache the per-id verdict for
    // the daemon's lifetime; the rare double-probe race during a cold-start
    // burst is harmless because the operation is idempotent.
    private readonly ConcurrentDictionary<string, bool> _liveSupportCache = new(StringComparer.Ordinal);
    private readonly object _disposeSync = new();
    private Task? _disposeTask;

    public AudioService(IAudioBackend backend)
    {
        ArgumentNullException.ThrowIfNull(backend);
        _backend = backend;
    }

    /// <summary>
    /// Production constructor — wraps the SDK via <see cref="SdkAudioBackend"/>.
    /// </summary>
    public AudioService(ICatalogProvider catalogProvider)
        : this(new SdkAudioBackend(catalogProvider))
    {
    }

    /// <summary>Active session ids; primarily a test hook.</summary>
    internal IReadOnlyCollection<string> ActiveSessionIds => (IReadOnlyCollection<string>)_sessions.Keys;

    public Task<TranscriptionResult> TranscribeFileAsync(
        string aliasOrId,
        string filePath,
        string? language = null,
        CancellationToken cancellationToken = default) =>
        TranscribeFileAsync(aliasOrId, aliasOrId, filePath, language, cancellationToken);

    internal async Task<TranscriptionResult> TranscribeFileAsync(
        string aliasOrId,
        string modelId,
        string filePath,
        string? language,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        await using var operation = await _audioSessions
            .RegisterAsync(modelId, cancellationToken)
            .ConfigureAwait(false);
        return await _backend
            .TranscribeFileAsync(aliasOrId, filePath, language, cancellationToken)
            .ConfigureAwait(false);
    }

    public IAsyncEnumerable<TranscriptionEvent> StreamFileAsync(
        string aliasOrId,
        string filePath,
        string? language = null,
        CancellationToken cancellationToken = default) =>
        StreamFileAsync(aliasOrId, aliasOrId, filePath, language, cancellationToken);

    internal async IAsyncEnumerable<TranscriptionEvent> StreamFileAsync(
        string aliasOrId,
        string modelId,
        string filePath,
        string? language,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        await using var operation = await _audioSessions
            .RegisterAsync(modelId, cancellationToken)
            .ConfigureAwait(false);
        await foreach (var transcriptionEvent in _backend
            .StreamFileAsync(aliasOrId, filePath, language, cancellationToken)
            .ConfigureAwait(false))
        {
            yield return transcriptionEvent;
        }
    }

    public async Task<IAudioLiveSession> OpenLiveSessionAsync(
        string aliasOrId,
        string? language = null,
        CancellationToken cancellationToken = default) =>
        await OpenLiveSessionAsync(
            aliasOrId,
            aliasOrId,
            language,
            cancellationToken).ConfigureAwait(false);

    internal async Task<IAudioLiveSession> OpenLiveSessionAsync(
        string aliasOrId,
        string modelId,
        string? language,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        var initialized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LiveSession? session = null;
        Exception? cleanupFailure = null;

        async Task CloseSessionAsync(CancellationToken closeToken)
        {
            await initialized.Task.ConfigureAwait(false);
            if (session is not null)
            {
                await session.CloseAsync(closeToken).ConfigureAwait(false);
            }
            else if (cleanupFailure is not null)
            {
                throw cleanupFailure;
            }
        }

        var operation = await _audioSessions
            .RegisterLiveAsync(modelId, CloseSessionAsync, cancellationToken)
            .ConfigureAwait(false);
        IAudioLiveBackendSession? inner = null;
        try
        {
            inner = await _backend.OpenLiveSessionAsync(aliasOrId, language, cancellationToken).ConfigureAwait(false);
            var sessionId = Guid.NewGuid().ToString("n");
            session = new LiveSession(this, sessionId, inner, operation);
            if (!_sessions.TryAdd(sessionId, session))
            {
                throw new InvalidOperationException($"Audio live session id collision for '{sessionId}'.");
            }
            inner = null;
            initialized.TrySetResult();
            return session;
        }
        catch (Exception openFailure)
        {
            try
            {
                if (session is not null)
                {
                    await session.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    try
                    {
                        if (inner is not null)
                        {
                            await inner.DisposeAsync().ConfigureAwait(false);
                        }
                    }
                    catch (Exception exception)
                    {
                        if (inner is not null && !inner.NativeResourcesReleased)
                        {
                            await operation.FailCleanupAsync(exception).ConfigureAwait(false);
                        }
                        throw;
                    }
                    finally
                    {
                        await operation.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
            catch (Exception exception)
            {
                cleanupFailure = exception;
                throw new AggregateException(openFailure, exception);
            }
            finally
            {
                initialized.TrySetResult();
            }
            throw;
        }
    }

    /// <summary>Looks up a live session by its server-assigned id.</summary>
    internal LiveSession? GetLiveSession(string sessionId)
        => _sessions.TryGetValue(sessionId, out var s) ? s : null;

    public async Task<bool> IsLiveSupportedAsync(string aliasOrId, CancellationToken cancellationToken = default)
        => await IsLiveSupportedAsync(aliasOrId, aliasOrId, cancellationToken).ConfigureAwait(false);

    internal async Task<bool> IsLiveSupportedAsync(
        string aliasOrId,
        string modelId,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aliasOrId);
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        if (_liveSupportCache.TryGetValue(aliasOrId, out var cached))
        {
            return cached;
        }
        await using var operation = await _audioSessions
            .RegisterAsync(modelId, cancellationToken)
            .ConfigureAwait(false);
        var supported = await _backend.IsLiveSupportedAsync(aliasOrId, cancellationToken).ConfigureAwait(false);
        _liveSupportCache[aliasOrId] = supported;
        return supported;
    }

    internal Task CloseModelAsync(
        string modelId,
        Func<CancellationToken, Task> unloadAsync,
        CancellationToken cancellationToken) =>
        _audioSessions.CloseModelAsync(modelId, unloadAsync, cancellationToken);

    internal async Task CloseAllAsync(CancellationToken cancellationToken)
    {
        await _audioSessions.BeginShutdownAsync(cancellationToken).ConfigureAwait(false);
        await _audioSessions.DrainAllAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Remove(string sessionId) => _sessions.TryRemove(sessionId, out _);

    public ValueTask DisposeAsync()
    {
        lock (_disposeSync)
        {
            return new ValueTask(_disposeTask ??= DisposeCoreAsync());
        }
    }

    private async Task DisposeCoreAsync()
    {
        await CloseAllAsync(CancellationToken.None).ConfigureAwait(false);
        await _audioSessions.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Concrete live-session handle. Forwards every operation to the
    /// underlying <see cref="IAudioLiveBackendSession"/>; removes itself
    /// from the parent registry on dispose.
    /// </summary>
    internal sealed class LiveSession : IAudioLiveSession
    {
        private readonly AudioService _owner;
        private readonly IAudioLiveBackendSession _inner;
        private readonly ModelOperationRegistry.Registration _operation;
        private readonly object _stopSync = new();
        private readonly object _lifecycleSync = new();
        private readonly CancellationTokenSource _stopCts = new();
        private Task? _stopTask;
        private Task? _disposeTask;
        private TaskCompletionSource? _appendsDrained;
        private Action? _unregisterDisconnectCleanup;
        private int _activeAppends;
        private bool _closing;

        public LiveSession(
            AudioService owner,
            string sessionId,
            IAudioLiveBackendSession inner,
            ModelOperationRegistry.Registration operation)
        {
            _owner = owner;
            SessionId = sessionId;
            _inner = inner;
            _operation = operation;
        }

        public string SessionId { get; }

        internal void SetDisconnectCleanupRegistration(Action unregister)
        {
            lock (_stopSync)
            {
                if (_disposeTask is not null)
                {
                    unregister();
                }
                else
                {
                    _unregisterDisconnectCleanup = unregister;
                }
            }
        }

        public async ValueTask AppendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken = default)
        {
            lock (_lifecycleSync)
            {
                ObjectDisposedException.ThrowIf(_closing, this);
                _activeAppends++;
            }

            try
            {
                await _inner.AppendAsync(pcm, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                lock (_lifecycleSync)
                {
                    if (--_activeAppends == 0)
                    {
                        _appendsDrained?.TrySetResult();
                    }
                }
            }
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            Task stopTask;
            lock (_stopSync)
            {
                if (_disposeTask is not null)
                {
                    return _stopTask is not null
                        ? WaitForStopAsync(_disposeTask, cancellationToken)
                        : _disposeTask.WaitAsync(cancellationToken);
                }
                BeginClosing();
                stopTask = _stopTask ??= StopCoreAsync();
            }
            return WaitForStopAsync(stopTask, cancellationToken);
        }

        private async Task WaitForStopAsync(Task stopTask, CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(
                static state =>
                {
                    try
                    {
                        ((CancellationTokenSource)state!).Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Native stop has already finished and the session was disposed.
                    }
                }, _stopCts);
            await stopTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        private async Task StopCoreAsync()
        {
            await WaitForAppendsAsync().ConfigureAwait(false);
            await _inner.StopAsync(_stopCts.Token).ConfigureAwait(false);
        }

        private void BeginClosing()
        {
            lock (_lifecycleSync)
            {
                _closing = true;
            }
        }

        private Task WaitForAppendsAsync()
        {
            lock (_lifecycleSync)
            {
                return _activeAppends == 0
                    ? Task.CompletedTask
                    : (_appendsDrained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
        }

        public IAsyncEnumerable<TranscriptionEvent> ReadEventsAsync(CancellationToken cancellationToken = default)
            => _inner.ReadEventsAsync(cancellationToken);

        internal async Task CloseAsync(CancellationToken cancellationToken)
        {
            try
            {
                await StopAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                await DisposeAsync().ConfigureAwait(false);
            }
        }

        public ValueTask DisposeAsync()
        {
            lock (_stopSync)
            {
                lock (_lifecycleSync)
                {
                    _closing = true;
                    var disposeTask = _disposeTask ??= DisposeCoreAsync(_stopTask);
                    _unregisterDisconnectCleanup?.Invoke();
                    _unregisterDisconnectCleanup = null;
                    return new ValueTask(disposeTask);
                }
            }
        }

        private async Task DisposeCoreAsync(Task? stopTask)
        {
            Exception? cleanupFailure = null;
            try
            {
                await WaitForAppendsAsync().ConfigureAwait(false);
                if (stopTask is not null)
                {
                    try
                    {
                        await stopTask.ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // StopAsync reports its own failure; disposal only waits for stop to finish.
                    }
                }
                await _inner.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                if (!_inner.NativeResourcesReleased)
                {
                    cleanupFailure = exception;
                }
                throw;
            }
            finally
            {
                try
                {
                    if (cleanupFailure is null)
                    {
                        await _operation.DisposeAsync().ConfigureAwait(false);
                    }
                    else
                    {
                        await _operation.FailCleanupAsync(cleanupFailure).ConfigureAwait(false);
                    }
                }
                finally
                {
                    _owner.Remove(SessionId);
                    _stopCts.Dispose();
                }
            }
        }
    }
}
