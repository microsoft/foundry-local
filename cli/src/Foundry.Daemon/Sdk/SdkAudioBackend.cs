// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Threading.Channels;
using Foundry.Core.Sdk.Dtos;
using Microsoft.AI.Foundry.Local;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Foundry.Daemon.Sdk;

/// <summary>
/// Production <see cref="IAudioBackend"/> backed by Foundry Local
/// <see cref="AudioSession"/> instances.
/// </summary>
internal sealed class SdkAudioBackend : IAudioBackend
{
    private readonly ICatalogProvider _catalogProvider;
    private readonly ILogger _logger;

    public SdkAudioBackend(ICatalogProvider catalogProvider, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(catalogProvider);
        _catalogProvider = catalogProvider;
        _logger = logger ?? NullLogger.Instance;
    }

    public async Task<TranscriptionResult> TranscribeFileAsync(
        string aliasOrId,
        string filePath,
        string? language,
        CancellationToken cancellationToken)
    {
        using var session = await AcquireSessionAsync(aliasOrId, language, cancellationToken).ConfigureAwait(false);
        using var request = new Request();
        request.AddItem(new AudioItem(filePath));
        using var cancellation = cancellationToken.Register(
            static state => ((Request)state!).Cancel(), request);
        using var response = await session.ProcessRequestAsync(request, cancellationToken).ConfigureAwait(false);
        var text = new System.Text.StringBuilder();
        string? detectedLanguage = null;
        double? duration = null;
        for (var i = 0; i < response.ItemCount; i++)
        {
            if (response.GetItem(i) is SpeechResultItem result)
            {
                text.Append(result.Text);
                detectedLanguage = result.Language ?? detectedLanguage;
                duration = ToSeconds(result.DurationMs) ?? duration;
            }
        }

        return new TranscriptionResult
        {
            Text = text.ToString(),
            Language = detectedLanguage ?? language,
            DurationSeconds = duration,
        };
    }

    public async IAsyncEnumerable<TranscriptionEvent> StreamFileAsync(
        string aliasOrId,
        string filePath,
        string? language,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var session = await AcquireSessionAsync(aliasOrId, language, cancellationToken).ConfigureAwait(false);
        session.SetStreaming(true);
        using var request = new Request();
        request.AddItem(new AudioItem(filePath));
        await using var stream = session.ProcessStreamingRequestAsync(request, cancellationToken);
        var normalizer = new SpeechEventNormalizer(language);
        await foreach (var transcriptionEvent in MergeTypedEventsAsync(
            ReadTypedEventsAsync(stream, normalizer, cancellationToken),
            ct => ReadAggregateAsync(stream, normalizer, ct),
            cancellationToken).ConfigureAwait(false))
        {
            yield return transcriptionEvent;
        }
    }

    internal static async IAsyncEnumerable<TranscriptionEvent> MergeTypedEventsAsync(
        IAsyncEnumerable<TranscriptionEvent> typedSegments,
        Func<CancellationToken, Task<TranscriptionEvent?>> getAggregate,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var item in typedSegments.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return item;
        }

        var aggregate = await getAggregate(cancellationToken).ConfigureAwait(false);
        if (aggregate is not null && !string.IsNullOrWhiteSpace(aggregate.Text))
        {
            yield return aggregate;
        }
    }

    private static async IAsyncEnumerable<TranscriptionEvent> ReadTypedEventsAsync(
        StreamingResponse stream,
        SpeechEventNormalizer normalizer,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var item in stream.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            TranscriptionEvent? transcriptionEvent;
            using (item)
            {
                transcriptionEvent = item is SpeechSegmentItem segment
                    ? normalizer.FromSegment(segment)
                    : null;
            }

            if (transcriptionEvent is not null)
            {
                yield return transcriptionEvent;
            }
        }
    }

    private static async Task<TranscriptionEvent?> ReadAggregateAsync(
        StreamingResponse stream,
        SpeechEventNormalizer normalizer,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var final = await stream.FinalResponse.ConfigureAwait(false);
        var results = new List<(string? Text, string? Language, long? DurationMs)>();
        for (var i = 0; i < final.ItemCount; i++)
        {
            if (final.GetItem(i) is SpeechResultItem result)
            {
                results.Add((result.Text, result.Language, result.DurationMs));
            }
        }

        return normalizer.FromAggregate(results);
    }

    internal static TranscriptionEvent? CreateAggregate(
        IEnumerable<(string? Text, string? Language, long? DurationMs)> results,
        string? fallbackLanguage)
    {
        var text = new System.Text.StringBuilder();
        string? detectedLanguage = null;
        double? duration = null;
        foreach (var result in results)
        {
            if (!string.IsNullOrWhiteSpace(result.Text))
            {
                text.Append(result.Text);
                detectedLanguage = result.Language ?? detectedLanguage;
                duration = ToSeconds(result.DurationMs) ?? duration;
            }
        }

        return text.Length == 0 ? null : new TranscriptionEvent
        {
            Text = text.ToString(),
            IsFinal = true,
            IsAggregate = true,
            Language = detectedLanguage ?? fallbackLanguage,
            DurationSeconds = duration,
        };
    }

    public async Task<IAudioLiveBackendSession> OpenLiveSessionAsync(
        string aliasOrId,
        string? language,
        CancellationToken cancellationToken)
    {
        var session = await AcquireSessionAsync(aliasOrId, language, cancellationToken).ConfigureAwait(false);
        Request? request = null;
        ItemQueue? queue = null;
        CancellationTokenSource? requestCts = null;
        try
        {
            session.SetStreaming(true);
            request = new Request();
            queue = new ItemQueue();
            request.AddItem(AudioItem.CreateFormatDescriptor("pcm", sampleRate: 16000, channels: 1));
            request.AddItem(queue, takeOwnership: false);
            requestCts = new CancellationTokenSource();
            var stream = session.ProcessStreamingRequestAsync(request, requestCts.Token);
            _logger.LogInformation(
                "Audio live session opened: model={AliasOrId} sampleRate={SampleRate} channels={Channels} language={Language}",
                aliasOrId,
                16000,
                1,
                string.IsNullOrWhiteSpace(language) ? "(default)" : language);
            return new SdkLiveSession(session, request, queue, stream, requestCts, language, _logger);
        }
        catch
        {
            requestCts?.Dispose();
            queue?.Dispose();
            request?.Dispose();
            session.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Probes whether <paramref name="aliasOrId"/> supports live PCM
    /// streaming by attempting to open and immediately tear down a live
    /// session. Unsupported requests use <see cref="FoundryLocalErrorCode.NotImplemented"/>
    /// rather than matching runtime diagnostic text. The code can be
    /// wrapped by the managed SDK.
    /// <see cref="ModelInfo"/>
    /// exposes <c>Task</c>, <c>Capabilities</c>, <c>InputModalities</c>,
    /// and <c>OutputModalities</c>, but none cleanly distinguishes
    /// whisper-style file-only models from nemotron-style live-streaming
    /// models — both report task=automatic-speech-recognition. The probe
    /// is authoritative.
    /// </summary>
    /// <remarks>
    /// Network, invalid-input/usage, cancellation, other internal, null, and unknown
    /// SDK codes propagate through <see cref="SdkErrorMapping"/> so the caller
    /// receives a classified failure instead of a success-shaped <c>false</c>.
    /// </remarks>
    public Task<bool> IsLiveSupportedAsync(string aliasOrId, CancellationToken cancellationToken) =>
        ProbeLiveSupportAsync(
            aliasOrId,
            ct => OpenLiveSessionAsync(aliasOrId, language: null, ct),
            cancellationToken);

    internal async Task<bool> ProbeLiveSupportAsync(
        string aliasOrId,
        Func<CancellationToken, Task<IAudioLiveBackendSession>> openSession,
        CancellationToken cancellationToken)
    {
        IAudioLiveBackendSession? session = null;
        try
        {
            session = await openSession(cancellationToken).ConfigureAwait(false);
            await session.StopAsync(cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (FoundryLocalException ex) when (IsLiveUnsupportedError(ex))
        {
            _logger.LogDebug(ex, "Audio live not supported by model={AliasOrId} (SDK exception)", aliasOrId);
            return false;
        }
        catch (FoundryLocalException ex)
        {
            throw SdkErrorMapping.ToException(ex, cancellationToken);
        }
        finally
        {
            if (session is not null)
            {
                try { await session.StopAsync(cancellationToken).ConfigureAwait(false); } catch { }
                try { await session.DisposeAsync().ConfigureAwait(false); } catch { }
            }
        }
    }

    internal static bool IsLiveUnsupportedError(FoundryLocalException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        var coded = SdkErrorMapping.FindCodedException(exception);
        return coded.ErrorCode == FoundryLocalErrorCode.NotImplemented;
    }

    private async Task<AudioSession> AcquireSessionAsync(
        string aliasOrId,
        string? language,
        CancellationToken cancellationToken)
    {
        var resolution = await ModelCatalogService
            .ResolveModelAsync(_catalogProvider, aliasOrId, cancellationToken)
            .ConfigureAwait(false);
        var model = resolution.Model ?? throw new Foundry.Core.Errors.ModelNotFoundException(aliasOrId);

        await model.LoadAsync(cancellationToken).ConfigureAwait(false);
        var session = new AudioSession(model);
        if (!string.IsNullOrWhiteSpace(language))
        {
            session.SetOptions(new RequestOptions
            {
                AdditionalOptions = new Dictionary<string, string> { ["language"] = language },
            });
        }
        return session;
    }

    internal static async Task WaitForPumpCompletionAsync(
        Task pumpTask,
        Action cancelRequest,
        CancellationToken cancellationToken)
    {
        try
        {
            await pumpTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelRequest();
            await pumpTask.ConfigureAwait(false);
            throw;
        }
    }

    private static double? ToSeconds(long? milliseconds) =>
        milliseconds is long value && value >= 0 ? value / 1000d : null;

    internal static void PushOwned<T>(T item, Action<T> push) where T : IDisposable
    {
        try
        {
            push(item);
        }
        catch
        {
            item.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Maps mutable SDK speech callbacks to stable, ordered DTO updates.
    /// SpeechSegmentItem callbacks can revise a hypothesis and can repeat a
    /// final callback; SpeechResultItem is the terminal authority.
    /// </summary>
    internal sealed class SpeechEventNormalizer
    {
        private readonly string? _fallbackLanguage;
        private readonly Dictionary<long, long> _sequencesByStartTime = [];
        private readonly HashSet<long> _finalizedSequences = [];
        private long _nextSequence;
        private long? _activeSequence;
        private long? _activeStartTime;
        private bool _activeUtteranceStart;
        private string? _activeSegmentId;

        public SpeechEventNormalizer(string? fallbackLanguage)
        {
            _fallbackLanguage = fallbackLanguage;
        }

        public TranscriptionEvent? FromSegment(SpeechSegmentItem segment) =>
            FromSegment(
                segment.Text,
                segment.Kind == SpeechSegmentKind.Final,
                segment.StartTimeMs,
                segment.EndTimeMs,
                segment.UtteranceStart,
                segment.Language);

        internal TranscriptionEvent? FromSegment(
            string text,
            bool isFinal,
            long? startTimeMs = null,
            long? endTimeMs = null,
            bool utteranceStart = false,
            string? language = null)
        {
            // SDK documents PARTIAL text as a cumulative hypothesis. Start
            // time identifies a segment without relying on mutable text or
            // end timestamps. Without timing, FINAL closes the current
            // segment; the next callback starts a new one even without
            // UtteranceStart. Untimed repeats cannot be distinguished from
            // identical speech in a new segment.
            // UtteranceStart describes the first segment, so it can remain
            // true across that segment's partial revisions and final.
            var startsNewUtterance = utteranceStart && !_activeUtteranceStart;
            long sequence;
            if (startTimeMs is long startTime)
            {
                if (!_sequencesByStartTime.TryGetValue(startTime, out sequence))
                {
                    if (!startsNewUtterance &&
                        _activeSequence is long active &&
                        _activeStartTime is null &&
                        !_finalizedSequences.Contains(active))
                    {
                        // Timing may first appear on a revision or final.
                        sequence = active;
                        _activeStartTime = startTime;
                    }
                    else
                    {
                        sequence = StartSegment(startTime, utteranceStart);
                    }
                    _sequencesByStartTime.Add(startTime, sequence);
                }
            }
            else
            {
                sequence = !startsNewUtterance &&
                    _activeSequence is long active &&
                    !_finalizedSequences.Contains(active)
                    ? active
                    : StartSegment(null, utteranceStart);
            }

            if (isFinal && !_finalizedSequences.Add(sequence))
            {
                return null;
            }

            if (!isFinal && _finalizedSequences.Contains(sequence))
            {
                // A late partial cannot replace a finalized segment.
                return null;
            }

            return new TranscriptionEvent
            {
                Text = text,
                IsFinal = isFinal,
                SegmentId = sequence == _activeSequence ? _activeSegmentId : $"sequence:{sequence}",
                Sequence = sequence,
                Language = language ?? _fallbackLanguage,
                OffsetSeconds = ToSeconds(startTimeMs),
                DurationSeconds = startTimeMs is long start && endTimeMs is long end && end > start
                    ? ToSeconds(end - start)
                    : null,
            };
        }

        private long StartSegment(long? startTime, bool utteranceStart)
        {
            var sequence = ++_nextSequence;
            _activeSequence = sequence;
            _activeStartTime = startTime;
            _activeUtteranceStart = utteranceStart;
            _activeSegmentId = $"sequence:{sequence}";
            return sequence;
        }

        public TranscriptionEvent? FromAggregate(
            IEnumerable<(string? Text, string? Language, long? DurationMs)> results) =>
            CreateAggregate(results, _fallbackLanguage);

    }

    private sealed class SdkLiveSession : IAudioLiveBackendSession
    {
        private readonly AudioSession _session;
        private readonly Request _request;
        private readonly ItemQueue _queue;
        private readonly StreamingResponse _stream;
        private readonly CancellationTokenSource _requestCts;
        private readonly ILogger _logger;
        private readonly Channel<TranscriptionEvent> _events;
        private readonly CancellationTokenSource _pumpCts = new();
        private readonly SpeechEventNormalizer _normalizer;
        private readonly Task _pumpTask;
        private Exception? _pumpException;
        private int _disposed;
        public bool NativeResourcesReleased { get; private set; }

        public SdkLiveSession(
            AudioSession session,
            Request request,
            ItemQueue queue,
            StreamingResponse stream,
            CancellationTokenSource requestCts,
            string? language,
            ILogger? logger = null)
        {
            _session = session;
            _request = request;
            _queue = queue;
            _stream = stream;
            _requestCts = requestCts;
            _logger = logger ?? NullLogger.Instance;
            _normalizer = new SpeechEventNormalizer(language);
            _events = Channel.CreateUnbounded<TranscriptionEvent>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = true,
            });
            _pumpTask = Task.Run(PumpAsync);
        }

        public ValueTask AppendAsync(ReadOnlyMemory<byte> pcm, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PushOwned(BytesItem.CreateOwned(pcm), _queue.Push);
            return ValueTask.CompletedTask;
        }

        public async Task StopAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _queue.MarkFinished();
            try
            {
                await WaitForPumpCompletionAsync(
                    _pumpTask,
                    () =>
                    {
                        _requestCts.Cancel();
                        _request.Cancel();
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("Audio live stop drain cancelled by caller.");
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Audio live event pump faulted during stop drain.");
                throw;
            }

            if (_pumpException is not null)
            {
                throw _pumpException;
            }
        }

        public IAsyncEnumerable<TranscriptionEvent> ReadEventsAsync(CancellationToken cancellationToken)
            => _events.Reader.ReadAllAsync(cancellationToken);

        private async Task PumpAsync()
        {
            try
            {
                await foreach (var item in _stream.WithCancellation(_pumpCts.Token).ConfigureAwait(false))
                {
                    TranscriptionEvent? transcriptionEvent;
                    using (item)
                    {
                        transcriptionEvent = item is SpeechSegmentItem segment
                            ? _normalizer.FromSegment(segment)
                            : null;
                    }

                    if (transcriptionEvent is not null)
                    {
                        await _events.Writer.WriteAsync(transcriptionEvent, _pumpCts.Token).ConfigureAwait(false);
                    }
                }

                var aggregate = await ReadAggregateAsync(
                    _stream, _normalizer, _pumpCts.Token).ConfigureAwait(false);
                if (aggregate is not null)
                {
                    await _events.Writer.WriteAsync(
                        aggregate,
                        _pumpCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // expected on dispose
            }
            catch (Exception ex)
            {
                _pumpException = ex;
                _events.Writer.TryComplete(ex);
                return;
            }
            _events.Writer.TryComplete();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1)
            {
                return;
            }
            _requestCts.Cancel();
            try { _request.Cancel(); } catch (ObjectDisposedException) { }
            try { _pumpCts.Cancel(); } catch (ObjectDisposedException) { }
            try
            {
                await _pumpTask.ConfigureAwait(false);
            }
            catch
            {
                // Pump exceptions are surfaced through the channel; suppress here.
            }
            _events.Writer.TryComplete();
            var failures = new List<Exception>();
            try
            {
                await _stream.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }

            DisposeResource(_request, failures);
            DisposeResource(_queue, failures);
            DisposeResource(_session, failures);
            NativeResourcesReleased = failures.Count == 0;
            DisposeResource(_requestCts, failures);
            DisposeResource(_pumpCts, failures);
            if (failures.Count == 1)
            {
                ExceptionDispatchInfo.Capture(failures[0]).Throw();
            }
            if (failures.Count > 1)
            {
                throw new AggregateException("Audio live session cleanup failed.", failures);
            }
        }

        private static void DisposeResource(IDisposable resource, List<Exception> failures)
        {
            try
            {
                resource.Dispose();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }
        }
    }
}
