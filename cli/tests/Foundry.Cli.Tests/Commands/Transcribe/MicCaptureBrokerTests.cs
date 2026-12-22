// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Foundry.Cli.Commands.Transcribe;
using Foundry.Core.Platform.Audio;

namespace Foundry.Cli.Tests.Commands.Transcribe;

[Trait("Category", "Unit")]
public class MicCaptureBrokerTests
{
    [Fact]
    public async Task BeginRecording_ReplaysPreRollChunksThenLiveChunks()
    {
        // Issue C: chunks captured BEFORE the user pressed Space must
        // arrive at the recording sink in order, so the leading word /
        // syllable isn't clipped.
        var mic = new ScriptedMic();
        await using var broker = new MicCaptureBroker(mic, MicrophoneCaptureFormat.Pcm16kHz16BitMono, 100);
        broker.Start(CancellationToken.None);

        // Push three pre-roll chunks before BeginRecording.
        mic.Push(Bytes(1));
        mic.Push(Bytes(2));
        mic.Push(Bytes(3));
        await mic.WaitUntilDeliveredAsync(3);

        using var recordingCts = new CancellationTokenSource();
        var chunks = broker.BeginRecording(recordingCts.Token);

        // After BeginRecording, push two live chunks.
        mic.Push(Bytes(4));
        mic.Push(Bytes(5));

        var collected = await CollectMarkersAsync(chunks, 5);

        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, collected.ToArray());

        broker.EndRecording();
    }

    [Fact]
    public async Task PreRoll_DropsOldestBeyondPreRollChunks()
    {
        // The ring is bounded — older audio than ~500 ms must be
        // discarded so we never inject pre-press audio the user would
        // perceive as an echo.
        var mic = new ScriptedMic();
        await using var broker = new MicCaptureBroker(mic, MicrophoneCaptureFormat.Pcm16kHz16BitMono, 100);
        broker.Start(CancellationToken.None);

        // Push more than PreRollChunks.
        var total = MicCaptureBroker.PreRollChunks + 3;
        for (var i = 0; i < total; i++)
        {
            mic.Push(Bytes((byte)(i + 1)));
        }
        await mic.WaitUntilDeliveredAsync(total);

        // The pre-roll should hold exactly the most recent PreRollChunks.
        Assert.Equal(MicCaptureBroker.PreRollChunks, broker.PreRollCountForTest());

        using var recordingCts = new CancellationTokenSource();
        var chunks = broker.BeginRecording(recordingCts.Token);
        var collected = await CollectMarkersAsync(chunks, MicCaptureBroker.PreRollChunks);

        // The replayed chunks should be the LAST PreRollChunks pushed.
        var expected = Enumerable.Range(total - MicCaptureBroker.PreRollChunks + 1, MicCaptureBroker.PreRollChunks)
            .Select(i => (byte)i)
            .ToArray();
        Assert.Equal(expected, collected.ToArray());

        broker.EndRecording();
    }

    [Fact]
    public async Task EndRecording_AllowsSubsequentBeginRecording_WithFreshPreRoll()
    {
        // After a stop, the broker must be reusable for the next
        // utterance — the next BeginRecording installs a fresh sink and
        // the pre-roll resumes filling.
        var mic = new ScriptedMic();
        await using var broker = new MicCaptureBroker(mic, MicrophoneCaptureFormat.Pcm16kHz16BitMono, 100);
        broker.Start(CancellationToken.None);

        // Cycle 1
        using var cts1 = new CancellationTokenSource();
        var chunks1 = broker.BeginRecording(cts1.Token);
        mic.Push(Bytes(10));
        var cycle1 = await CollectMarkersAsync(chunks1, 1);
        Assert.Equal(new byte[] { 10 }, cycle1.ToArray());
        broker.EndRecording();

        // After EndRecording, push a fresh pre-roll chunk before cycle 2.
        mic.Push(Bytes(20));
        await mic.WaitUntilDeliveredAsync(2); // total of 2 pushed

        using var cts2 = new CancellationTokenSource();
        var chunks2 = broker.BeginRecording(cts2.Token);
        mic.Push(Bytes(30));

        var collected = await CollectMarkersAsync(chunks2, 2);

        Assert.Equal(new byte[] { 20, 30 }, collected.ToArray());
    }

    [Fact]
    public async Task DisposeAsync_DisposesUnderlyingMic_ExactlyOnce()
    {
        var mic = new ScriptedMic();
        var broker = new MicCaptureBroker(mic, MicrophoneCaptureFormat.Pcm16kHz16BitMono, 100);
        broker.Start(CancellationToken.None);

        await broker.DisposeAsync();
        await broker.DisposeAsync(); // idempotent

        Assert.Equal(1, mic.DisposeCount);
    }

    [Fact]
    public async Task BeginRecording_SurfacesPumpFailure_AsTypedException()
    {
        // The pump must capture the first error from the underlying
        // IMicrophoneCapture (no device, denied permission, unsupported
        // platform) and surface it via BeginRecording — the session
        // converts it to a typed FoundryException for the user.
        var failure = new InvalidOperationException("no microphone");
        var mic = new FailingMic(failure);
        await using var broker = new MicCaptureBroker(mic, MicrophoneCaptureFormat.Pcm16kHz16BitMono, 100);
        broker.Start(CancellationToken.None);

        // Give the pump a moment to start and observe the failure.
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                broker.BeginRecording(CancellationToken.None);
                await Task.Delay(20);
                continue;
            }
            catch (InvalidOperationException ex) when (ReferenceEquals(ex, failure))
            {
                return; // success
            }
        }
        Assert.Fail("Broker did not surface pump failure within 2 s.");
    }

    [Fact]
    public async Task PumpFailureMidRecording_PropagatesToActiveSink()
    {
        // If the mic pump fails AFTER an active recording has started,
        // the broker must propagate the exception through the chunk
        // stream so the recording task can surface a typed error rather
        // than silently completing with whatever audio it had.
        var mic = new DelayedFailingMic(failAfterChunks: 2, failure: new InvalidOperationException("mic gone"));
        await using var broker = new MicCaptureBroker(mic, MicrophoneCaptureFormat.Pcm16kHz16BitMono, 100);
        broker.Start(CancellationToken.None);

        using var recordingCts = new CancellationTokenSource();
        var chunks = broker.BeginRecording(recordingCts.Token);

        // Drain — should yield a couple of chunks, then throw the pump's failure.
        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in chunks.ConfigureAwait(false))
            {
                // Just drain; we expect the failure mid-stream.
            }
        });
        Assert.Equal("mic gone", thrown.Message);
    }

    // Reads chunk markers inline (no Task.Run) with a generous cancellation
    // timeout, so collection never depends on the thread pool scheduling a
    // fresh task — the source of the flaky 2 s WaitAsync timeouts under parallel
    // CI load. The replayed pre-roll chunks are already buffered in the sink, so
    // on success this completes in microseconds regardless of pool state.
    private static async Task<List<byte>> CollectMarkersAsync(
        IAsyncEnumerable<ReadOnlyMemory<byte>> chunks,
        int count)
    {
        var timeout = TimeSpan.FromSeconds(10);
        using var cts = new CancellationTokenSource(timeout);
        var collected = new List<byte>();
        try
        {
            await foreach (var chunk in chunks.WithCancellation(cts.Token).ConfigureAwait(false))
            {
                collected.Add(chunk.Span[0]);
                if (collected.Count == count)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Collected {collected.Count}/{count} markers within {timeout.TotalSeconds:0}s.");
        }

        return collected;
    }

    private sealed class FailingMic : IMicrophoneCapture
    {
        private readonly Exception _failure;
        public FailingMic(Exception failure) => _failure = failure;
        public bool IsSupported => true;
#pragma warning disable CS1998
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> StartAsync(
            MicrophoneCaptureFormat format,
            int chunkMilliseconds,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            throw _failure;
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }
#pragma warning restore CS1998
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class DelayedFailingMic : IMicrophoneCapture
    {
        private readonly int _failAfterChunks;
        private readonly Exception _failure;
        public DelayedFailingMic(int failAfterChunks, Exception failure)
        {
            _failAfterChunks = failAfterChunks;
            _failure = failure;
        }
        public bool IsSupported => true;
        public async IAsyncEnumerable<ReadOnlyMemory<byte>> StartAsync(
            MicrophoneCaptureFormat format,
            int chunkMilliseconds,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            for (var i = 0; i < _failAfterChunks; i++)
            {
                await Task.Delay(10, cancellationToken).ConfigureAwait(false);
                yield return new byte[] { (byte)(i + 1) };
            }
            throw _failure;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static byte[] Bytes(byte marker) => new[] { marker };

    /// <summary>
    /// Test mic that delivers chunks pushed by the test on demand.
    /// Tracks the count of chunks the broker pump has actually consumed
    /// so tests can synchronise (the broker pump runs on the thread
    /// pool — we'd otherwise race on push-then-snapshot).
    /// </summary>
    private sealed class ScriptedMic : IMicrophoneCapture
    {
        private readonly Channel<byte[]> _channel = Channel.CreateUnbounded<byte[]>();
        private int _delivered;
        public bool IsSupported => true;
        public int DisposeCount { get; private set; }

        public void Push(byte[] chunk) => _channel.Writer.TryWrite(chunk);

        public async Task WaitUntilDeliveredAsync(int target)
        {
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (Volatile.Read(ref _delivered) < target && DateTime.UtcNow < deadline)
            {
                await Task.Delay(5);
            }
            if (Volatile.Read(ref _delivered) < target)
            {
                throw new TimeoutException($"Only {_delivered}/{target} chunks delivered within 2 s.");
            }
        }

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> StartAsync(
            MicrophoneCaptureFormat format,
            int chunkMilliseconds,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            while (await _channel.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
            {
                while (_channel.Reader.TryRead(out var chunk))
                {
                    yield return chunk;
                    Interlocked.Increment(ref _delivered);
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            return ValueTask.CompletedTask;
        }
    }
}
