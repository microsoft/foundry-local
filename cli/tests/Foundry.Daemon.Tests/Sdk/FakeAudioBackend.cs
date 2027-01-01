// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Sdk;

namespace Foundry.Daemon.Tests.Sdk;

/// <summary>
/// In-memory <see cref="IAudioBackend"/> double for unit tests. Records
/// every call so assertions can verify which method ran with which args.
/// </summary>
internal sealed class FakeAudioBackend : IAudioBackend
{
    public List<(string Alias, string FilePath, string? Language)> TranscribeFileCalls { get; } = new();
    public List<(string Alias, string FilePath, string? Language)> StreamFileCalls { get; } = new();
    public List<(string Alias, string? Language)> OpenLiveCalls { get; } = new();
    public List<FakeLiveSession> OpenedSessions { get; } = new();

    public TranscriptionResult TranscribeFileResult { get; set; } = new() { Text = string.Empty };
    public List<TranscriptionEvent> StreamFileEvents { get; } = new();
    public TaskCompletionSource OpenLiveStarted { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task? OpenLiveDelay { get; set; }

    public Task<TranscriptionResult> TranscribeFileAsync(string aliasOrId, string filePath, string? language, CancellationToken cancellationToken)
    {
        TranscribeFileCalls.Add((aliasOrId, filePath, language));
        return Task.FromResult(TranscribeFileResult);
    }

    public async IAsyncEnumerable<TranscriptionEvent> StreamFileAsync(string aliasOrId, string filePath, string? language, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        StreamFileCalls.Add((aliasOrId, filePath, language));
        foreach (var evt in StreamFileEvents)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return evt;
            await Task.Yield();
        }
    }

    public async Task<IAudioLiveBackendSession> OpenLiveSessionAsync(
        string aliasOrId,
        string? language,
        CancellationToken cancellationToken)
    {
        OpenLiveCalls.Add((aliasOrId, language));
        OpenLiveStarted.TrySetResult();
        if (OpenLiveDelay is not null)
        {
            await OpenLiveDelay.WaitAsync(cancellationToken);
        }
        if (OpenLiveThrows is not null)
        {
            throw OpenLiveThrows;
        }
        var session = new FakeLiveSession();
        OpenedSessions.Add(session);
        return session;
    }

    /// <summary>If non-null, <see cref="OpenLiveSessionAsync"/> throws this instead of opening.</summary>
    public Exception? OpenLiveThrows { get; set; }

    public List<string> IsLiveSupportedCalls { get; } = new();
    public bool? IsLiveSupportedResult { get; set; }
    public Task<bool> IsLiveSupportedAsync(string aliasOrId, CancellationToken cancellationToken)
    {
        IsLiveSupportedCalls.Add(aliasOrId);
        if (IsLiveSupportedResult is bool b)
        {
            return Task.FromResult(b);
        }
        // Default: probe by attempting to open.
        try
        {
            _ = OpenLiveSessionAsync(aliasOrId, language: null, cancellationToken).GetAwaiter().GetResult();
            return Task.FromResult(true);
        }
        catch
        {
            return Task.FromResult(false);
        }
    }
}

/// <summary>Recording fake live session — exposes the PCM chunks Append received.</summary>
internal sealed class FakeLiveSession : IAudioLiveBackendSession
{
    private readonly Channel<TranscriptionEvent> _events = Channel.CreateUnbounded<TranscriptionEvent>();
    private int _stopCalls;

    public List<byte[]> AppendedChunks { get; } = new();
    public int StopCalls => Volatile.Read(ref _stopCalls);
    public int DisposeCalls { get; private set; }
    public TaskCompletionSource AppendStarted { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource AppendCompleted { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource StopStarted { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource StopCompleted { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource DisposeStarted { get; } =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationToken StopCancellationToken { get; private set; }
    public bool DisposedBeforeStopCompleted { get; private set; }
    public Task? AppendDelay { get; set; }
    public Task? StopDelay { get; set; }
    public Exception? DisposeException { get; set; }
    public Exception? StopException { get; set; }
    public bool ReleaseNativeResourcesOnDisposeFailure { get; set; }
    public bool NativeResourcesReleased { get; private set; }

    public async ValueTask AppendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken)
    {
        AppendStarted.TrySetResult();
        if (AppendDelay is not null)
        {
            await AppendDelay.WaitAsync(cancellationToken);
        }
        AppendedChunks.Add(pcm.ToArray());
        AppendCompleted.TrySetResult();
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _stopCalls);
        StopCancellationToken = cancellationToken;
        StopStarted.TrySetResult();
        try
        {
            if (StopDelay is not null)
            {
                await StopDelay.WaitAsync(cancellationToken);
            }
            if (StopException is not null)
            {
                throw StopException;
            }
            _events.Writer.TryComplete();
        }
        finally
        {
            StopCompleted.TrySetResult();
        }
    }

    public IAsyncEnumerable<TranscriptionEvent> ReadEventsAsync(CancellationToken cancellationToken)
        => _events.Reader.ReadAllAsync(cancellationToken);

    /// <summary>Pushes an event into the session's stream (test hook).</summary>
    public ValueTask PushEventAsync(TranscriptionEvent evt) => _events.Writer.WriteAsync(evt);

    /// <summary>Closes the events stream without invoking <see cref="StopAsync"/>.</summary>
    public void CompleteEvents() => _events.Writer.TryComplete();

    public ValueTask DisposeAsync()
    {
        DisposeCalls++;
        DisposedBeforeStopCompleted = !StopCompleted.Task.IsCompleted;
        DisposeStarted.TrySetResult();
        _events.Writer.TryComplete();
        NativeResourcesReleased = DisposeException is null || ReleaseNativeResourcesOnDisposeFailure;
        if (DisposeException is not null)
        {
            return ValueTask.FromException(DisposeException);
        }
        return ValueTask.CompletedTask;
    }
}
