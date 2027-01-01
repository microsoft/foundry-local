// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Threading.Channels;
using Foundry.Core.Platform.Audio;

namespace Foundry.Cli.Commands.Transcribe;

/// <summary>
/// Persistent microphone wrapper with a small head-of-utterance pre-roll
/// buffer. Opens the underlying <see cref="IMicrophoneCapture"/> exactly
/// once per <c>foundry transcribe</c> session and continuously consumes
/// PCM chunks: while no recording is active they fill a bounded ring of
/// the most recent <see cref="PreRollChunks"/> chunks; when
/// <see cref="BeginRecording"/> is called the ring is replayed into the
/// active recording sink (the SDK live session for streaming models, or
/// the in-memory PCM accumulator for file-mode models) and subsequent
/// chunks are routed straight to that sink until <see cref="EndRecording"/>
/// completes the cycle.
/// </summary>
/// <remarks>
/// <para>
/// Why a pre-roll: there is real latency between the user pressing Space
/// and the mic actually delivering its first PCM chunk to the SDK live
/// session — opening the SDK session over IPC takes hundreds of ms, and
/// <c>waveInStart</c>'s first 100 ms buffer needs to fill before the
/// kernel callback fires. Without pre-roll the first ~300-500 ms of audio
/// is lost — exactly the leading word or syllable the user speaks on
/// press. Replaying the most recent ~500 ms of pre-press audio into the
/// sink covers the worst-case open/start latency without sounding like
/// an echo of audio from before the user pressed Space.
/// </para>
/// <para>
/// Why <see cref="PreRollChunks"/> = 5 (~500 ms at 100 ms chunks): one
/// chunk covers <c>waveInStart</c>'s first-buffer fill, two cover the
/// IPC <c>audio.live.open</c> round-trip in the median case, and the
/// remaining two absorb tail latency from a slow daemon spawn. Larger
/// values start re-injecting audio the user spoke before the press; we
/// pick the smallest size that still reliably covers the head-of-
/// utterance gap on a Windows dev box.
/// </para>
/// <para>
/// Threading: a single background "pump" task owns the mic enumerator
/// and demuxes chunks to either the ring buffer or the active sink under
/// <see cref="_lock"/>. <see cref="BeginRecording"/> /
/// <see cref="EndRecording"/> and <see cref="DisposeAsync"/> are
/// caller-thread synchronous; only the pump touches the mic.
/// </para>
/// <para>
/// Side-effect note: holding the mic open continuously means the OS
/// "microphone in use" indicator appears as soon as <see cref="StartAsync"/>
/// is called (typically when <c>foundry transcribe</c> launches), not
/// when the user first holds Space. Document this in the welcome banner.
/// </para>
/// </remarks>
internal sealed class MicCaptureBroker : IAsyncDisposable
{
    /// <summary>
    /// Pre-roll size in chunks. With the standard 100 ms chunk cadence
    /// this covers ~500 ms of audio — chosen to bound the worst-case
    /// SDK live-session open + mic-start latency without injecting more
    /// pre-press audio than the user would expect.
    /// </summary>
    internal const int PreRollChunks = 5;

    /// <summary>
    /// Bound on the per-recording sink channel. Sized to ~3 seconds of
    /// audio at 100 ms chunks before drop-oldest kicks in. Matches the
    /// existing <see cref="RecordingPipeline.AppendQueueCapacity"/>
    /// envelope so the broker can never become the bottleneck.
    /// </summary>
    internal const int SinkCapacityChunks = 32;

    private readonly IMicrophoneCapture _mic;
    private readonly MicrophoneCaptureFormat _format;
    private readonly int _chunkMilliseconds;
    private readonly object _lock = new();
    private readonly Queue<ReadOnlyMemory<byte>> _preRoll = new(PreRollChunks);

    private CancellationTokenSource? _pumpCts;
    private Task? _pumpTask;
    private Channel<ReadOnlyMemory<byte>>? _activeSink;
    private bool _disposed;
    // Captured first error from the pump (mic open failure, permission
    // denied, unsupported platform, etc). BeginRecording surfaces this
    // synchronously so the session loop can convert it into a typed
    // FoundryException instead of silently producing zero audio.
    private Exception? _pumpFailure;

    public MicCaptureBroker(
        IMicrophoneCapture mic,
        MicrophoneCaptureFormat format,
        int chunkMilliseconds)
    {
        ArgumentNullException.ThrowIfNull(mic);
        ArgumentNullException.ThrowIfNull(format);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkMilliseconds);
        _mic = mic;
        _format = format;
        _chunkMilliseconds = chunkMilliseconds;
    }

    /// <summary>
    /// Opens the underlying microphone and starts the pump task. Cheap
    /// and non-blocking — the pump runs on the thread pool. The mic
    /// remains open until <see cref="DisposeAsync"/> is called.
    /// </summary>
    public void Start(CancellationToken sessionToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_pumpTask is not null)
        {
            throw new InvalidOperationException("MicCaptureBroker is already started.");
        }
        _pumpCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
        _pumpTask = Task.Run(() => RunPumpAsync(_pumpCts.Token), _pumpCts.Token);
    }

    /// <summary>
    /// Snapshot the pre-roll, install a fresh sink, and return an async
    /// sequence that begins with the pre-roll chunks and continues with
    /// every live chunk until <see cref="EndRecording"/> is called (or
    /// <paramref name="recordingToken"/> fires). The returned enumerator
    /// must be fully consumed by the caller. The sink is bounded with
    /// drop-oldest semantics so the pump never blocks on a slow consumer;
    /// callers should treat the stream as best-effort recent audio.
    /// </summary>
    public IAsyncEnumerable<ReadOnlyMemory<byte>> BeginRecording(CancellationToken recordingToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        // Surface mic open / permission / unsupported-platform failures
        // captured by the pump. Without this, BeginRecording would hand
        // back an empty stream and the user would see "Recording..." with
        // no audio and no diagnostic.
        var failure = Volatile.Read(ref _pumpFailure);
        if (failure is not null)
        {
            throw failure;
        }

        var sink = Channel.CreateBounded<ReadOnlyMemory<byte>>(
            new BoundedChannelOptions(SinkCapacityChunks)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = true,
            });

        ReadOnlyMemory<byte>[] preRollSnapshot;
        lock (_lock)
        {
            if (_activeSink is not null)
            {
                throw new InvalidOperationException(
                    "MicCaptureBroker.BeginRecording called while a previous recording was still active.");
            }
            preRollSnapshot = _preRoll.ToArray();
            _preRoll.Clear();
            _activeSink = sink;
        }

        // Replay the pre-roll BEFORE returning so the sink begins with
        // those chunks in arrival order. TryWrite is safe — we just
        // created the channel and nobody else can be writing.
        foreach (var chunk in preRollSnapshot)
        {
            sink.Writer.TryWrite(chunk);
        }

        return sink.Reader.ReadAllAsync(recordingToken);
    }

    /// <summary>
    /// Detach the active sink and complete its writer so the consumer's
    /// async enumerator drains. Subsequent mic chunks resume populating
    /// the pre-roll ring for the next utterance. Idempotent.
    /// </summary>
    public void EndRecording()
    {
        Channel<ReadOnlyMemory<byte>>? toComplete;
        lock (_lock)
        {
            toComplete = _activeSink;
            _activeSink = null;
        }
        toComplete?.Writer.TryComplete();
    }

    /// <summary>
    /// Test-only: peek at the current pre-roll depth so unit tests can
    /// assert ring fill / drop / drain without exercising the mic.
    /// </summary>
    internal int PreRollCountForTest()
    {
        lock (_lock)
        {
            return _preRoll.Count;
        }
    }

    private async Task RunPumpAsync(CancellationToken pumpToken)
    {
        Exception? failure = null;
        try
        {
            await foreach (var chunk in _mic.StartAsync(_format, _chunkMilliseconds, pumpToken).ConfigureAwait(false))
            {
                Channel<ReadOnlyMemory<byte>>? sink;
                lock (_lock)
                {
                    sink = _activeSink;
                    if (sink is null)
                    {
                        // No active recording — the chunk goes into the
                        // pre-roll ring; oldest is dropped on overflow.
                        if (_preRoll.Count >= PreRollChunks)
                        {
                            _preRoll.Dequeue();
                        }
                        _preRoll.Enqueue(chunk);
                    }
                }

                if (sink is not null)
                {
                    // Bounded + drop-oldest, never blocks the pump even
                    // if the consumer is briefly slow.
                    sink.Writer.TryWrite(chunk);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Pump cancelled — graceful shutdown path.
        }
        catch (Exception ex)
        {
            // Capture the first failure so a subsequent BeginRecording
            // can surface it as a typed error instead of silently
            // producing no audio. Common causes: missing mic, denied
            // permission, unsupported OS implementation throwing.
            failure = ex;
            Interlocked.CompareExchange(ref _pumpFailure, ex, null);
        }
        finally
        {
            // Propagate failure into the active sink (if any) so the
            // in-flight recording sees the exception instead of silently
            // completing with no audio. EndRecording() is unconditional
            // so the sink reader exits in either case.
            if (failure is not null)
            {
                Channel<ReadOnlyMemory<byte>>? sink;
                lock (_lock)
                {
                    sink = _activeSink;
                    _activeSink = null;
                }
                sink?.Writer.TryComplete(failure);
            }
            else
            {
                EndRecording();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;

        EndRecording();

        var cts = _pumpCts;
        _pumpCts = null;
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        }

        var pump = _pumpTask;
        _pumpTask = null;
        if (pump is not null)
        {
            try { await pump.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch { /* swallow — DisposeAsync must not throw on shutdown. */ }
        }

        cts?.Dispose();
        await _mic.DisposeAsync().ConfigureAwait(false);
    }
}
