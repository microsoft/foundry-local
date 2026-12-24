// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Sdk;
using Microsoft.AI.Foundry.Local;
using NSubstitute;

namespace Foundry.Daemon.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class SdkAudioBackendTests
{
    [Theory]
    [InlineData(false, "streaming not supported")]
    [InlineData(true, "Live audio is unavailable.")]
    public async Task LiveProbe_NotImplemented_ReturnsFalseAndDisposesSession(bool failsDuringStop, string message)
    {
        var failure = new FoundryLocalException("Error executing streaming request.",
            new FoundryLocalException(message, FoundryLocalErrorCode.NotImplemented));
        var live = Substitute.For<IAudioLiveBackendSession>();
        live.StopAsync(Arg.Any<CancellationToken>()).Returns(_ => throw failure);
        var sdk = new SdkAudioBackend(Substitute.For<ICatalogProvider>());

        var supported = await sdk.ProbeLiveSupportAsync("whisper",
            _ => failsDuringStop
                ? Task.FromResult(live)
                : Task.FromException<IAudioLiveBackendSession>(failure),
            CancellationToken.None);

        Assert.False(supported);
        if (failsDuringStop)
        {
            await live.Received(1).DisposeAsync();
        }
    }

    [Theory]
    [InlineData(FoundryLocalErrorCode.Internal, "model failed", ErrorCode.InternalError)]
    [InlineData(FoundryLocalErrorCode.Internal, "streaming not supported", ErrorCode.InternalError)]
    [InlineData(FoundryLocalErrorCode.Network, "connection failed", ErrorCode.NetworkError)]
    [InlineData(FoundryLocalErrorCode.InvalidArgument, "invalid input", ErrorCode.InvalidArgument)]
    public async Task LiveProbe_OtherWrappedFailures_SurfaceAsErrors(
        FoundryLocalErrorCode code, string message, ErrorCode expected)
    {
        var failure = new FoundryLocalException("Error executing streaming request.",
            new FoundryLocalException(message, code));
        var sdk = new SdkAudioBackend(Substitute.For<ICatalogProvider>());

        var ex = await Assert.ThrowsAnyAsync<FoundryException>(() =>
            sdk.ProbeLiveSupportAsync("whisper",
                _ => Task.FromException<IAudioLiveBackendSession>(failure), CancellationToken.None));

        Assert.Equal(expected, ex.ErrorCode);
        Assert.Contains(message, ex.Message, StringComparison.Ordinal);
        Assert.Same(failure, ex.InnerException);
    }

    [Fact]
    public void Normalize_ActiveSegmentRevisions_ReuseSegmentIdentity()
    {
        var normalizer = new SdkAudioBackend.SpeechEventNormalizer(null);
        var partial = normalizer.FromSegment("hel", isFinal: false, startTimeMs: 0);
        var revised = normalizer.FromSegment("hello", isFinal: false);
        var final = normalizer.FromSegment("hello ", isFinal: true, startTimeMs: 0);

        Assert.NotNull(partial);
        Assert.NotNull(revised);
        Assert.NotNull(final);
        Assert.Same(partial.SegmentId, revised.SegmentId);
        Assert.Same(partial.SegmentId, final.SegmentId);
    }

    [Theory]
    [InlineData(null, null, null, true)]
    [InlineData(null, null, 0L, true)]
    [InlineData(null, 0L, 0L, true)]
    [InlineData(null, 0L, null, true)]
    [InlineData(0L, null, 0L, true)]
    [InlineData(0L, null, null, true)]
    [InlineData(0L, 0L, 0L, true)]
    [InlineData(0L, 0L, null, true)]
    [InlineData(null, null, 0L, false)]
    [InlineData(0L, null, null, false)]
    public void Normalize_FirstSegmentRevisions_KeepIdentityAcrossUtteranceStartFlags(
        long? partialStart, long? revisionStart, long? finalStart, bool revisionUtteranceStart)
    {
        var normalizer = new SdkAudioBackend.SpeechEventNormalizer(null);
        var partial = normalizer.FromSegment(
            "hel", isFinal: false, startTimeMs: partialStart, utteranceStart: true);
        var revised = normalizer.FromSegment(
            "hello", isFinal: false, startTimeMs: revisionStart, utteranceStart: revisionUtteranceStart);
        var final = normalizer.FromSegment(
            "hello ", isFinal: true, startTimeMs: finalStart, utteranceStart: true);
        var next = normalizer.FromSegment("world", isFinal: true, utteranceStart: true);

        Assert.NotNull(partial);
        Assert.NotNull(revised);
        Assert.NotNull(final);
        Assert.NotNull(next);
        Assert.Equal(partial.SegmentId, revised.SegmentId);
        Assert.Equal(partial.SegmentId, final.SegmentId);
        Assert.Equal(partial.Sequence, revised.Sequence);
        Assert.Equal(partial.Sequence, final.Sequence);
        Assert.NotEqual(final.SegmentId, next.SegmentId);
        Assert.NotEqual(final.Sequence, next.Sequence);
        var accumulator = new TranscriptionEventAccumulator();
        foreach (var item in new[] { partial, revised, final, next })
        {
            accumulator.Add(item);
        }
        Assert.Equal("hello world", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);
    }

    [Theory]
    [InlineData(null, null, 0L)]
    [InlineData(null, 0L, 0L)]
    [InlineData(0L, null, 0L)]
    [InlineData(0L, null, null)]
    public async Task Normalize_OptionalTiming_KeepsActiveSegmentIdentity(
        long? partialStart, long? revisionStart, long? finalStart)
    {
        var normalizer = new SdkAudioBackend.SpeechEventNormalizer(null);
        var partial = normalizer.FromSegment("hel", isFinal: false, startTimeMs: partialStart);
        var revised = normalizer.FromSegment("hello", isFinal: false, startTimeMs: revisionStart);
        var final = normalizer.FromSegment("hello ", isFinal: true, startTimeMs: finalStart, endTimeMs: 500);
        var next = normalizer.FromSegment("world", isFinal: true, startTimeMs: 1000);

        Assert.NotNull(partial);
        Assert.NotNull(revised);
        Assert.NotNull(final);
        Assert.NotNull(next);
        Assert.Equal(partial.SegmentId, revised.SegmentId);
        Assert.Equal(partial.SegmentId, final.SegmentId);
        Assert.Equal(partial.Sequence, final.Sequence);
        Assert.NotEqual(final.Sequence, next.Sequence);
        foreach (var aggregate in new TranscriptionEvent?[]
        {
            null,
            new() { Text = " ", IsFinal = true, IsAggregate = true },
        })
        {
            var events = await CollectAsync(SdkAudioBackend.MergeTypedEventsAsync(
                Segments(partial, revised, final, next),
                _ => Task.FromResult(aggregate),
                CancellationToken.None));
            var accumulator = new TranscriptionEventAccumulator();
            foreach (var item in events)
            {
                accumulator.Add(item);
            }
            Assert.Equal("hello world", accumulator.Text);
            Assert.False(accumulator.HasUnfinishedSegments);
        }
    }

    [Fact]
    public void Normalize_LateTimedCallbacks_DoNotChangeActiveUntimedSegment()
    {
        var normalizer = new SdkAudioBackend.SpeechEventNormalizer(null);
        var first = normalizer.FromSegment("hello ", isFinal: true, startTimeMs: 0);
        var current = normalizer.FromSegment("wo", isFinal: false);
        Assert.Null(normalizer.FromSegment("hello ", isFinal: true, startTimeMs: 0));
        Assert.Null(normalizer.FromSegment("hel", isFinal: false, startTimeMs: 0));
        var final = normalizer.FromSegment("world", isFinal: true, startTimeMs: 1000);

        Assert.NotNull(first);
        Assert.NotNull(current);
        Assert.NotNull(final);
        Assert.Equal(current.Sequence, final.Sequence);
        Assert.Equal(current.SegmentId, final.SegmentId);
        Assert.Equal(2L, final.Sequence);
        Assert.Null(normalizer.FromSegment("world", isFinal: true, startTimeMs: 1000));
    }

    [Fact]
    public void Normalize_EarlierTimedFinal_DoesNotReplaceActiveTimedSegment()
    {
        var normalizer = new SdkAudioBackend.SpeechEventNormalizer(null);
        var first = normalizer.FromSegment("hel", isFinal: false, startTimeMs: 0);
        var current = normalizer.FromSegment("wo", isFinal: false, startTimeMs: 1000);
        var earlierFinal = normalizer.FromSegment("hello ", isFinal: true, startTimeMs: 0);
        var final = normalizer.FromSegment("world", isFinal: true);

        Assert.NotNull(first);
        Assert.NotNull(current);
        Assert.NotNull(earlierFinal);
        Assert.NotNull(final);
        Assert.Equal(first.SegmentId, earlierFinal.SegmentId);
        Assert.Equal(current.SegmentId, final.SegmentId);
        Assert.Equal(current.Sequence, final.Sequence);
        var accumulator = new TranscriptionEventAccumulator();
        foreach (var item in new[] { first, current, earlierFinal, final })
        {
            accumulator.Add(item);
        }
        Assert.Equal("hello world", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Normalize_ExplicitNewUtterance_DoesNotBindTimingToPreviousPartial(bool includeFirstSegment)
    {
        var normalizer = new SdkAudioBackend.SpeechEventNormalizer(null);
        if (includeFirstSegment)
        {
            Assert.NotNull(normalizer.FromSegment("first ", isFinal: true, utteranceStart: true));
        }
        var partial = normalizer.FromSegment("hello", isFinal: false);
        var next = normalizer.FromSegment("world", isFinal: true, startTimeMs: 1000, utteranceStart: true);

        Assert.NotNull(partial);
        Assert.NotNull(next);
        Assert.NotEqual(partial.Sequence, next.Sequence);
        Assert.NotEqual(partial.SegmentId, next.SegmentId);
    }

    [Theory]
    [InlineData("hello ", "world", "hello world")]
    [InlineData("yes ", "yes ", "yes yes ")]
    public async Task Normalize_UntimedFinalOnlySegments_PreservesBothWithoutAggregate(
        string firstText, string secondText, string expectedText)
    {
        var normalizer = new SdkAudioBackend.SpeechEventNormalizer("en");
        var first = normalizer.FromSegment(firstText, isFinal: true);
        var second = normalizer.FromSegment(secondText, isFinal: true);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(1L, first.Sequence);
        Assert.Equal(2L, second.Sequence);
        Assert.NotEqual(first.SegmentId, second.SegmentId);
        Assert.Null(first.OffsetSeconds);
        Assert.Null(second.OffsetSeconds);
        Assert.Equal("en", second.Language);

        var events = await CollectAsync(SdkAudioBackend.MergeTypedEventsAsync(
            Segments(first, second),
            _ => Task.FromResult(normalizer.FromAggregate([(" ", null, null)])),
            CancellationToken.None));
        Assert.Equal(2, events.Count);
        var accumulator = new TranscriptionEventAccumulator();
        foreach (var item in events)
        {
            accumulator.Add(item);
        }
        Assert.Equal(expectedText, accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);
    }

    [Fact]
    public void Normalize_UntimedPartialThenFinal_KeepsIdentityUntilNextSegment()
    {
        var normalizer = new SdkAudioBackend.SpeechEventNormalizer(null);
        var partial = normalizer.FromSegment("hel", isFinal: false);
        var revised = normalizer.FromSegment("hello", isFinal: false);
        var final = normalizer.FromSegment("hello ", isFinal: true);
        var next = normalizer.FromSegment("world", isFinal: true);

        Assert.NotNull(partial);
        Assert.NotNull(revised);
        Assert.NotNull(final);
        Assert.NotNull(next);
        Assert.Equal(partial.SegmentId, revised.SegmentId);
        Assert.Equal(partial.SegmentId, final.SegmentId);
        Assert.Equal(partial.Sequence, final.Sequence);
        Assert.NotEqual(final.SegmentId, next.SegmentId);
        var accumulator = new TranscriptionEventAccumulator();
        foreach (var item in new[] { partial, revised, final, next })
        {
            accumulator.Add(item);
        }
        Assert.Equal("hello world", accumulator.Text);
        Assert.False(accumulator.HasUnfinishedSegments);
    }

    [Fact]
    public void Normalize_TimedSegments_DeduplicatesFinalsAndPreservesRepeatedSpeech()
    {
        var normalizer = new SdkAudioBackend.SpeechEventNormalizer(null);
        var first = normalizer.FromSegment("yes ", isFinal: true, startTimeMs: 0, endTimeMs: 250);
        var duplicate = normalizer.FromSegment("yes ", isFinal: true, startTimeMs: 0, endTimeMs: 250);
        var latePartial = normalizer.FromSegment("yes", isFinal: false, startTimeMs: 0);
        var second = normalizer.FromSegment("yes ", isFinal: true, startTimeMs: 500, endTimeMs: 750);

        Assert.NotNull(first);
        Assert.Null(duplicate);
        Assert.Null(latePartial);
        Assert.NotNull(second);
        Assert.NotEqual(first.Sequence, second.Sequence);
        Assert.NotEqual(first.SegmentId, second.SegmentId);
        Assert.Equal(0.5, second.OffsetSeconds);
        Assert.Equal(0.25, second.DurationSeconds);
    }

    [Fact]
    public void Normalize_UtteranceStart_PreservesIdenticalUntimedSegments()
    {
        var normalizer = new SdkAudioBackend.SpeechEventNormalizer(null);
        var first = normalizer.FromSegment("yes ", isFinal: true);
        var second = normalizer.FromSegment("yes ", isFinal: true, utteranceStart: true);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first.Sequence, second.Sequence);
    }

    [Fact]
    public void CreateAggregate_MultipleResults_JoinsAllNonblankTextAndPreservesMetadata()
    {
        var aggregate = SdkAudioBackend.CreateAggregate(
        [
            ("hello ", "en", 1000),
            ("  ", "ignored", 99000),
            ("world ", null, null),
            (null, "ignored", 99000),
            ("again ", "fr", 2000),
        ], "fallback");

        Assert.NotNull(aggregate);
        Assert.Equal("hello world again ", aggregate.Text);
        Assert.True(aggregate.IsAggregate);
        Assert.True(aggregate.IsFinal);
        Assert.Equal("fr", aggregate.Language);
        Assert.Equal(2, aggregate.DurationSeconds);
    }

    [Fact]
    public void CreateAggregate_MissingMetadata_UsesFallbackLanguage()
    {
        var aggregate = SdkAudioBackend.CreateAggregate(
        [
            ("hello ", null, null),
            ("world", null, null),
        ], "en");

        Assert.NotNull(aggregate);
        Assert.Equal("hello world", aggregate.Text);
        Assert.Equal("en", aggregate.Language);
        Assert.Null(aggregate.DurationSeconds);
    }

    [Fact]
    public void CreateAggregate_LaterMissingMetadata_PreservesEarlierMetadata()
    {
        var aggregate = SdkAudioBackend.CreateAggregate(
        [
            ("hello ", "en", 1000),
            ("world", null, null),
        ], "fallback");

        Assert.NotNull(aggregate);
        Assert.Equal("hello world", aggregate.Text);
        Assert.Equal("en", aggregate.Language);
        Assert.Equal(1, aggregate.DurationSeconds);
    }

    [Fact]
    public void CreateAggregate_NoNonblankResults_DoesNotEmitAggregate()
    {
        Assert.Null(SdkAudioBackend.CreateAggregate([], "en"));
        Assert.Null(SdkAudioBackend.CreateAggregate(
        [
            ("", "en", 1000),
            (" \t", "en", 1000),
            (null, "en", 1000),
        ], "en"));
    }

    [Fact]
    public void PushOwned_SuccessfulPush_TransfersOwnershipWithoutDisposing()
    {
        var item = new DisposableProbe();
        DisposableProbe? pushedItem = null;

        SdkAudioBackend.PushOwned(item, value => pushedItem = value);

        Assert.Same(item, pushedItem);
        Assert.False(item.IsDisposed);
    }

    [Fact]
    public void PushOwned_ThrowingPush_DisposesItem()
    {
        var item = new DisposableProbe();
        var expected = new InvalidOperationException("push failed");

        var actual = Assert.Throws<InvalidOperationException>(
            () => SdkAudioBackend.PushOwned<DisposableProbe>(item, _ => throw expected));

        Assert.Same(expected, actual);
        Assert.True(item.IsDisposed);
    }

    [Fact]
    public async Task MergeTypedEventsAsync_MultipleFinalSegments_AppendsTaggedAggregate()
    {
        var aggregateCalls = 0;
        var events = await CollectAsync(SdkAudioBackend.MergeTypedEventsAsync(
            Segments(
                new TranscriptionEvent { Text = "hello ", IsFinal = true },
                new TranscriptionEvent { Text = "world", IsFinal = true }),
            _ =>
            {
                aggregateCalls++;
                return Task.FromResult(SdkAudioBackend.CreateAggregate(
                [
                    ("hello ", null, null),
                    ("world", null, null),
                ], null));
            },
            CancellationToken.None));

        Assert.Equal(1, aggregateCalls);
        Assert.Equal(new[] { "hello ", "world", "hello world" }, events.Select(item => item.Text));
        Assert.All(events, item => Assert.True(item.IsFinal));
        Assert.False(events[0].IsAggregate);
        Assert.False(events[1].IsAggregate);
        Assert.True(events[2].IsAggregate);
        var accumulator = new TranscriptionEventAccumulator();
        foreach (var item in events)
        {
            accumulator.Add(item);
        }
        Assert.Equal("hello world", accumulator.Text);
    }

    [Fact]
    public async Task MergeTypedEventsAsync_RepeatedFinalSegmentsRemainOrderedBeforeAggregate()
    {
        var events = await CollectAsync(SdkAudioBackend.MergeTypedEventsAsync(
            Segments(
                new TranscriptionEvent { Text = "yes ", IsFinal = true, OffsetSeconds = 0 },
                new TranscriptionEvent { Text = "yes ", IsFinal = true, OffsetSeconds = 0.5 }),
            _ => Task.FromResult<TranscriptionEvent?>(new()
            {
                Text = "yes yes ",
                IsFinal = true,
                IsAggregate = true,
            }),
            CancellationToken.None));

        Assert.Equal(new[] { "yes ", "yes ", "yes yes " }, events.Select(item => item.Text));
        Assert.Equal(new double?[] { 0, 0.5, null }, events.Select(item => item.OffsetSeconds));
        Assert.True(events[^1].IsAggregate);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task MergeTypedEventsAsync_BlankAggregate_DoesNotEraseFinalizedSegments(string aggregateText)
    {
        var events = await CollectAsync(SdkAudioBackend.MergeTypedEventsAsync(
            Segments(new TranscriptionEvent { Text = "spoken words", IsFinal = true }),
            _ => Task.FromResult<TranscriptionEvent?>(new()
            {
                Text = aggregateText,
                IsFinal = true,
                IsAggregate = true,
            }),
            CancellationToken.None));

        var final = Assert.Single(events);
        Assert.Equal("spoken words", final.Text);
        Assert.False(final.IsAggregate);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MergeTypedEventsAsync_PartialThenCancellationOrError_DoesNotCompleteAsSuccess(
        bool cancel)
    {
        var aggregateCalls = 0;
        var emitted = new List<TranscriptionEvent>();
        Exception failure = cancel
            ? new OperationCanceledException("cancelled")
            : new InvalidOperationException("SDK stream failed");
        var merged = SdkAudioBackend.MergeTypedEventsAsync(
            PartialThenFailure(failure),
            _ => { aggregateCalls++; return Task.FromResult<TranscriptionEvent?>(new() { Text = "partial", IsFinal = true }); },
            CancellationToken.None);

        var exception = await Record.ExceptionAsync(async () =>
        {
            await foreach (var item in merged)
            {
                emitted.Add(item);
            }
        });

        Assert.IsType(failure.GetType(), exception);
        Assert.Equal(0, aggregateCalls);
        Assert.False(Assert.Single(emitted).IsFinal);
    }

    [Fact]
    public async Task WaitForPumpCompletionAsync_FinalAfterFormerTwoSecondBoundary_IsPreserved()
    {
        var timeProvider = new ManualDelayTimeProvider();
        TranscriptionEvent? forwarded = null;
        var cancellationCalls = 0;

        async Task PumpAsync()
        {
            await Task.Delay(TimeSpan.FromSeconds(3), timeProvider);
            forwarded = new TranscriptionEvent
            {
                Text = "late final",
                IsFinal = true,
            };
        }

        var drain = SdkAudioBackend.WaitForPumpCompletionAsync(
            PumpAsync(),
            () => cancellationCalls++,
            CancellationToken.None);

        timeProvider.Advance(TimeSpan.FromSeconds(2));
        Assert.False(drain.IsCompleted);
        Assert.Null(forwarded);

        timeProvider.Advance(TimeSpan.FromSeconds(1));
        await drain;

        Assert.Equal("late final", forwarded!.Text);
        Assert.True(forwarded.IsFinal);
        Assert.Equal(0, cancellationCalls);
    }

    [Fact]
    public async Task WaitForPumpCompletionAsync_CallerCancellation_CancelsRequestAndPropagates()
    {
        var pump = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var cancellationCalls = 0;
        var drain = SdkAudioBackend.WaitForPumpCompletionAsync(
            pump.Task,
            () =>
            {
                cancellationCalls++;
                pump.SetCanceled(cancellation.Token);
            },
            cancellation.Token);

        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => drain);
        Assert.Equal(1, cancellationCalls);
    }

    [Fact]
    public async Task WaitForPumpCompletionAsync_CallerCancellation_WaitsForCancelledPumpToFinish()
    {
        var pump = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource();
        var drain = SdkAudioBackend.WaitForPumpCompletionAsync(
            pump.Task,
            requestCancelled.SetResult,
            cancellation.Token);

        cancellation.Cancel();
        await requestCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(drain.IsCompleted);

        pump.SetException(new OperationCanceledException(cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => drain.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static async IAsyncEnumerable<TranscriptionEvent> Segments(params TranscriptionEvent[] events)
    {
        foreach (var item in events)
        {
            await Task.Yield();
            yield return item;
        }
    }

    private static async IAsyncEnumerable<TranscriptionEvent> PartialThenFailure(Exception failure,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        yield return new TranscriptionEvent { Text = "partial", IsFinal = false };
        cancellationToken.ThrowIfCancellationRequested();
        throw failure;
    }

    private static async Task<List<TranscriptionEvent>> CollectAsync(IAsyncEnumerable<TranscriptionEvent> events)
    {
        var result = new List<TranscriptionEvent>();
        await foreach (var item in events)
        {
            result.Add(item);
        }
        return result;
    }

    private sealed class DisposableProbe : IDisposable
    {
        public bool IsDisposed { get; private set; }

        public void Dispose() => IsDisposed = true;
    }

    private sealed class ManualDelayTimeProvider : TimeProvider
    {
        private ManualTimer? _timer;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            Assert.Null(_timer);
            return _timer = new ManualTimer(callback, state, dueTime, period);
        }

        public void Advance(TimeSpan elapsed) => _timer!.Advance(elapsed);

        private sealed class ManualTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period) : ITimer
        {
            private TimeSpan _remaining = dueTime;
            private TimeSpan _period = period;
            private bool _disposed;

            public bool Change(TimeSpan due, TimeSpan repeat)
            {
                if (_disposed)
                {
                    return false;
                }
                _remaining = due;
                _period = repeat;
                return true;
            }

            public void Advance(TimeSpan elapsed)
            {
                if (_disposed || _remaining == Timeout.InfiniteTimeSpan)
                {
                    return;
                }
                _remaining -= elapsed;
                if (_remaining > TimeSpan.Zero)
                {
                    return;
                }

                callback(state);
                _remaining = _period;
            }

            public void Dispose() => _disposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
