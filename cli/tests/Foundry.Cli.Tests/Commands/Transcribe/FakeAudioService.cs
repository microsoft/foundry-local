// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Transcribe;

/// <summary>
/// Test double for <see cref="IAudioService"/> / <see cref="IAudioLiveSession"/>.
/// Lets each test enqueue a script of <see cref="TranscriptionEvent"/>s and
/// records every PCM append + Stop call.
/// </summary>
internal sealed class FakeAudioService : IAudioService
{
    public List<string> StreamFileCalls { get; } = new();
    public List<TranscriptionEvent> StreamFileEvents { get; } = new();
    public List<string> TranscribeFileCalls { get; } = new();
    /// <summary>Result returned from TranscribeFileAsync. Defaults to empty.</summary>
    public TranscriptionResult TranscribeFileResult { get; set; } = new() { Text = string.Empty };
    public List<TranscriptionEvent> LiveEvents { get; } = new();
    public List<string> OpenLiveSessionCalls { get; } = new();
    public int LiveStopCalls { get; private set; }

    public Task<TranscriptionResult> TranscribeFileAsync(
        string aliasOrId, string filePath, string? language = null, CancellationToken cancellationToken = default)
    {
        TranscribeFileCalls.Add(filePath);
        return Task.FromResult(TranscribeFileResult);
    }

    public async IAsyncEnumerable<TranscriptionEvent> StreamFileAsync(
        string aliasOrId, string filePath, string? language = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        StreamFileCalls.Add(filePath);
        foreach (var e in StreamFileEvents)
        {
            await Task.Yield();
            yield return e;
        }
    }

    public Task<IAudioLiveSession> OpenLiveSessionAsync(
        string aliasOrId, string? language = null, CancellationToken cancellationToken = default)
    {
        OpenLiveSessionCalls.Add(aliasOrId);
        return Task.FromResult<IAudioLiveSession>(new FakeLiveSession(this, LiveEvents));
    }

    public bool LiveSupported { get; set; } = true;
    public List<string> IsLiveSupportedCalls { get; } = new();
    public Task<bool> IsLiveSupportedAsync(string aliasOrId, CancellationToken cancellationToken = default)
    {
        IsLiveSupportedCalls.Add(aliasOrId);
        return Task.FromResult(LiveSupported);
    }

    private sealed class FakeLiveSession : IAudioLiveSession
    {
        private readonly FakeAudioService _owner;
        private readonly List<TranscriptionEvent> _events;
        public List<int> AppendedChunkSizes { get; } = new();
        public int Stops { get; private set; }

        public FakeLiveSession(FakeAudioService owner, List<TranscriptionEvent> events)
        {
            _owner = owner;
            _events = events;
        }

        public ValueTask AppendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken = default)
        {
            AppendedChunkSizes.Add(pcm.Length);
            return ValueTask.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            Stops++;
            _owner.LiveStopCalls++;
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<TranscriptionEvent> ReadEventsAsync(
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var e in _events)
            {
                await Task.Yield();
                yield return e;
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
