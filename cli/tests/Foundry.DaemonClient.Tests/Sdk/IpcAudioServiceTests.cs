// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Sdk;
using Foundry.DaemonClient.Tests.TestDoubles;

namespace Foundry.DaemonClient.Tests.Sdk;

public class IpcAudioServiceTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamFileAsync_StreamsTranscriptEvents_AndCompletes()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<AudioTranscribeFileArgs>((opId, args, ct) =>
        {
            Assert.Equal("whisper", args.AliasOrId);
            Assert.Equal("/tmp/a.wav", args.FilePath);
            return FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.StreamEvent(opId, new TranscriptionEvent { Text = "hello ", IsFinal = false }, IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
                FakeIpcClient.StreamEvent(opId, new TranscriptionEvent { Text = "world", IsFinal = true, Language = "en" }, IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
                FakeIpcClient.EmptyResponse(opId),
            }, ct);
        });
        var sut = new IpcAudioService(new FakeFoundryDaemonGateway(client));

        var events = new List<TranscriptionEvent>();
        await foreach (var evt in sut.StreamFileAsync("whisper", "/tmp/a.wav"))
        {
            events.Add(evt);
        }

        Assert.Equal(2, events.Count);
        Assert.Equal("hello ", events[0].Text);
        Assert.Equal("world", events[1].Text);
        Assert.True(events[1].IsFinal);
        Assert.Equal(IpcOps.AudioTranscribeFile, client.Calls[0].OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TranscribeFileAsync_AggregatesStreamEvents_IntoSingleResult()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<AudioTranscribeFileArgs>((opId, _, ct) => FakeIpcClient.AsStream(new IpcMessage[]
        {
            FakeIpcClient.StreamEvent(opId, new TranscriptionEvent { Text = "good ", IsFinal = false, SegmentId = "first", Sequence = 1 }, IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
            FakeIpcClient.StreamEvent(opId, new TranscriptionEvent { Text = "good morning", IsFinal = true, SegmentId = "first", Sequence = 1, Language = "en", DurationSeconds = 1.4 }, IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
            FakeIpcClient.EmptyResponse(opId),
        }, ct));
        var sut = new IpcAudioService(new FakeFoundryDaemonGateway(client));

        var result = await sut.TranscribeFileAsync("whisper", "/tmp/a.wav");

        Assert.Equal("good morning", result.Text);
        Assert.Equal("en", result.Language);
        Assert.Equal(1.4, result.DurationSeconds);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TranscribeFileAsync_LegacyPartialAndFinalShareOneSegment()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<AudioTranscribeFileArgs>((opId, _, ct) => FakeIpcClient.AsStream(
        [
            FakeIpcClient.StreamEvent(opId, new TranscriptionEvent { Text = "good", IsFinal = false },
                IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
            FakeIpcClient.StreamEvent(opId, new TranscriptionEvent { Text = "good morning", IsFinal = true },
                IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
            FakeIpcClient.EmptyResponse(opId),
        ], ct));
        var sut = new IpcAudioService(new FakeFoundryDaemonGateway(client));

        var result = await sut.TranscribeFileAsync("whisper", "/tmp/a.wav");

        Assert.Equal("good morning", result.Text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [Trait("Category", "Unit")]
    public async Task TranscribeFileAsync_LegacyRevisionsAndRepeatedFinals_SurviveBlankAggregate(string aggregateText)
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<AudioTranscribeFileArgs>((opId, _, ct) => FakeIpcClient.AsStream(
        [
            FakeIpcClient.StreamEvent(opId, new TranscriptionEvent { Text = "go", IsFinal = false },
                IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
            FakeIpcClient.StreamEvent(opId, new TranscriptionEvent { Text = "go ", IsFinal = false },
                IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
            FakeIpcClient.StreamEvent(opId, new TranscriptionEvent { Text = "go ", IsFinal = true },
                IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
            FakeIpcClient.StreamEvent(opId, new TranscriptionEvent { Text = "go", IsFinal = true },
                IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
            FakeIpcClient.StreamEvent(opId, new TranscriptionEvent
            {
                Text = aggregateText,
                IsFinal = true,
                IsAggregate = true,
            }, IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
            FakeIpcClient.EmptyResponse(opId),
        ], ct));
        var sut = new IpcAudioService(new FakeFoundryDaemonGateway(client));

        var result = await sut.TranscribeFileAsync("whisper", "/tmp/a.wav");

        Assert.Equal("go go", result.Text);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TranscribeFileAsync_LegacyTimedFinals_DeduplicateCallbacksNotRepeatedSpeech()
    {
        var events = new TranscriptionEvent[]
        {
            new() { Text = "ye", IsFinal = false },
            new() { Text = "yes ", IsFinal = true, OffsetSeconds = 0, DurationSeconds = 0.5 },
            new() { Text = "yes ", IsFinal = true, OffsetSeconds = 0, DurationSeconds = 0.5 },
            new() { Text = "yes ", IsFinal = true, OffsetSeconds = 0.5, DurationSeconds = 0.5 },
            new() { Text = "yes ", IsFinal = true, OffsetSeconds = 0, DurationSeconds = 0.5 },
        };
        var client = new FakeIpcClient();
        client.EnqueueStream<AudioTranscribeFileArgs>((opId, _, ct) => FakeIpcClient.AsStream(
            events.Select(evt => (IpcMessage)FakeIpcClient.StreamEvent(
                opId, evt, IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"))
                .Append(FakeIpcClient.EmptyResponse(opId)), ct));
        var sut = new IpcAudioService(new FakeFoundryDaemonGateway(client));

        var result = await sut.TranscribeFileAsync("whisper", "/tmp/a.wav");

        Assert.Equal("yes yes ", result.Text);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [Trait("Category", "Unit")]
    public async Task TranscribeFileAsync_LegacyDurationOnlyFinals_PreserveRepeatedSpeech(string? aggregateText)
    {
        var events = new List<TranscriptionEvent>
        {
            new() { Text = "yes ", IsFinal = true, DurationSeconds = 0.5 },
            new() { Text = "ye", IsFinal = false },
            new() { Text = "yes ", IsFinal = true, DurationSeconds = 0.5 },
        };
        if (aggregateText is not null)
        {
            events.Add(new TranscriptionEvent { Text = aggregateText, IsFinal = true, IsAggregate = true });
        }
        var client = new FakeIpcClient();
        client.EnqueueStream<AudioTranscribeFileArgs>((opId, _, ct) => FakeIpcClient.AsStream(
            events.Select(evt => (IpcMessage)FakeIpcClient.StreamEvent(
                opId, evt, IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"))
                .Append(FakeIpcClient.EmptyResponse(opId)), ct));
        var sut = new IpcAudioService(new FakeFoundryDaemonGateway(client));

        var result = await sut.TranscribeFileAsync("whisper", "/tmp/a.wav");

        Assert.Equal("yes yes ", result.Text);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TranscribeFileAsync_UnfinishedSegmentWithoutAggregate_IsNotSuccess()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<AudioTranscribeFileArgs>((opId, _, ct) => FakeIpcClient.AsStream(
        [
            FakeIpcClient.StreamEvent(opId,
                Segment("unfinished hypothesis", isFinal: false, "segment-1", sequence: 1),
                IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
            FakeIpcClient.EmptyResponse(opId),
        ], ct));
        var sut = new IpcAudioService(new FakeFoundryDaemonGateway(client));

        var failure = await Assert.ThrowsAsync<FoundryException>(
            () => sut.TranscribeFileAsync("whisper", "/tmp/a.wav"));

        Assert.Equal(ErrorCode.InternalError, failure.ErrorCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task TranscribeFileAsync_NormalizesPartialCorrectionsSegmentAndTerminalAggregate()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<AudioTranscribeFileArgs>((opId, _, ct) => FakeIpcClient.AsStream(new IpcMessage[]
        {
            // FakeIpcClient serializes these through the source-generated IPC
            // context. This is therefore the same DTO boundary used by a real
            // daemon connection, not a direct in-memory event handoff.
            FakeIpcClient.StreamEvent(opId, Segment("good", isFinal: false, "segment-1", sequence: 1), IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
            FakeIpcClient.StreamEvent(opId, Segment("good morning", isFinal: false, "segment-1", sequence: 1), IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
            FakeIpcClient.StreamEvent(opId, Segment("good morning", isFinal: true, "segment-1", sequence: 1, offsetSeconds: 0, durationSeconds: 1.2), IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
            FakeIpcClient.StreamEvent(opId, Aggregate("good morning", sequence: 2, durationSeconds: 1.2), IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
            FakeIpcClient.EmptyResponse(opId),
        }, ct));
        var sut = new IpcAudioService(new FakeFoundryDaemonGateway(client));

        var result = await sut.TranscribeFileAsync("whisper", "/tmp/a.wav");

        Assert.Equal("good morning", result.Text);
        Assert.Equal(1.2, result.DurationSeconds);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamFileAsync_RoundTripsSegmentIdentitySequenceAndAggregateThroughIpc()
    {
        var expected = Aggregate("authoritative result", sequence: 9, durationSeconds: 1.2);
        var client = new FakeIpcClient();
        client.EnqueueStream<AudioTranscribeFileArgs>((opId, _, ct) => FakeIpcClient.AsStream(
        [
            FakeIpcClient.StreamEvent(opId, expected, IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
            FakeIpcClient.EmptyResponse(opId),
        ], ct));
        var sut = new IpcAudioService(new FakeFoundryDaemonGateway(client));

        var events = new List<TranscriptionEvent>();
        await foreach (var transcriptionEvent in sut.StreamFileAsync("whisper", "/tmp/a.wav"))
        {
            events.Add(transcriptionEvent);
        }
        var actual = Assert.Single(events);

        Assert.Equal("authoritative result", actual.Text);
        Assert.Null(actual.SegmentId);
        Assert.Equal(9, actual.Sequence);
        Assert.True(actual.IsAggregate);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [MemberData(nameof(FinalTranscriptSequences))]
    public async Task TranscribeFileAsync_NormalizesFinalsWithoutDroppingDistinctOrRepeatedSpeech(
        IReadOnlyList<TranscriptionEvent> events,
        string expected)
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<AudioTranscribeFileArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(
                events.Select(evt => (IpcMessage)FakeIpcClient.StreamEvent(
                    opId, evt, IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"))
                .Append(FakeIpcClient.EmptyResponse(opId)),
                ct));
        var sut = new IpcAudioService(new FakeFoundryDaemonGateway(client));

        var result = await sut.TranscribeFileAsync("whisper", "/tmp/a.wav");

        Assert.Equal(expected, result.Text);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamFileAsync_CancellationTearsDownCleanly()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<AudioTranscribeFileArgs>((opId, _, ct) => InfiniteStream(opId, ct));
        var sut = new IpcAudioService(new FakeFoundryDaemonGateway(client));

        using var cts = new CancellationTokenSource();
        var enumerator = sut.StreamFileAsync("whisper", "/tmp/a.wav", cancellationToken: cts.Token).GetAsyncEnumerator();
        try
        {
            // First chunk arrives.
            Assert.True(await enumerator.MoveNextAsync());
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await enumerator.MoveNextAsync());
        }
        finally
        {
            await enumerator.DisposeAsync();
        }
        Assert.True(client.Disposed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LiveSession_OpenAppendStop_HappyPath()
    {
        var controlClient = new FakeIpcClient();
        var eventsClient = new FakeIpcClient();
        var gateway = new TwoClientGateway(controlClient, eventsClient);

        controlClient.EnqueueResponse<AudioLiveOpenArgs, AudioLiveOpenResponse>(
            (opId, args) => new AudioLiveOpenResponse("session-1"));
        controlClient.EnqueueResponse<AudioLiveAppendArgs, EmptyArgs>((_, _) => new EmptyArgs());
        controlClient.EnqueueResponse<AudioLiveStopArgs, EmptyArgs>((_, _) => new EmptyArgs());

        eventsClient.EnqueueStream<AudioLiveEventsArgs>((opId, args, ct) =>
        {
            Assert.Equal("session-1", args.SessionId);
            return FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.StreamEvent(opId, new TranscriptionEvent { Text = "hi", IsFinal = false }, IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
                FakeIpcClient.StreamEvent(opId, new TranscriptionEvent { Text = "hi there", IsFinal = true }, IpcDtosJsonContext.Default.TranscriptionEvent, "transcript"),
                FakeIpcClient.EmptyResponse(opId),
            }, ct);
        });

        var sut = new IpcAudioService(gateway);

        await using var session = await sut.OpenLiveSessionAsync("whisper", "en");
        await session.AppendAsync(new byte[] { 1, 2, 3 });

        var collected = new List<TranscriptionEvent>();
        await foreach (var evt in session.ReadEventsAsync())
        {
            collected.Add(evt);
        }

        await session.StopAsync();

        // Verify call ordering and op ids.
        Assert.Equal(IpcOps.AudioLiveOpen, controlClient.Calls[0].OpId);
        Assert.Equal(IpcOps.AudioLiveAppend, controlClient.Calls[1].OpId);
        Assert.Equal(IpcOps.AudioLiveStop, controlClient.Calls[2].OpId);
        Assert.Equal(IpcOps.AudioLiveEvents, eventsClient.Calls[0].OpId);

        // Append payload reaches the daemon args verbatim.
        var append = (AudioLiveAppendArgs)controlClient.Calls[1].Args!;
        Assert.Equal("session-1", append.SessionId);
        Assert.Equal(new byte[] { 1, 2, 3 }, append.Pcm);

        Assert.Equal(2, collected.Count);
        Assert.Equal("hi there", collected[1].Text);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LiveSession_DisposeAsync_SendsBestEffortStop_AndIsIdempotent()
    {
        var controlClient = new FakeIpcClient();
        var eventsClient = new FakeIpcClient();
        var gateway = new TwoClientGateway(controlClient, eventsClient);

        controlClient.EnqueueResponse<AudioLiveOpenArgs, AudioLiveOpenResponse>(
            (_, _) => new AudioLiveOpenResponse("session-2"));
        // One stop response is enough — second dispose call is a no-op.
        controlClient.EnqueueResponse<AudioLiveStopArgs, EmptyArgs>((_, _) => new EmptyArgs());
        eventsClient.EnqueueStream<AudioLiveEventsArgs>((opId, _, ct) => FakeIpcClient.AsStream(Array.Empty<IpcMessage>(), ct));

        var sut = new IpcAudioService(gateway);
        var session = await sut.OpenLiveSessionAsync("whisper");

        await session.DisposeAsync();
        await session.DisposeAsync();
        await session.DisposeAsync();

        Assert.Equal(IpcOps.AudioLiveStop, controlClient.Calls[1].OpId);
        // Exactly one stop request: dispose is idempotent.
        Assert.Equal(2, controlClient.Calls.Count);
        Assert.True(controlClient.Disposed);
        Assert.True(eventsClient.Disposed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LiveSession_StopAsync_BeforeDispose_DoesNotResend_StopOnDispose()
    {
        var controlClient = new FakeIpcClient();
        var eventsClient = new FakeIpcClient();
        var gateway = new TwoClientGateway(controlClient, eventsClient);

        controlClient.EnqueueResponse<AudioLiveOpenArgs, AudioLiveOpenResponse>(
            (_, _) => new AudioLiveOpenResponse("session-3"));
        controlClient.EnqueueResponse<AudioLiveStopArgs, EmptyArgs>((_, _) => new EmptyArgs());
        eventsClient.EnqueueStream<AudioLiveEventsArgs>((opId, _, ct) => FakeIpcClient.AsStream(Array.Empty<IpcMessage>(), ct));

        var sut = new IpcAudioService(gateway);
        var session = await sut.OpenLiveSessionAsync("whisper");

        await session.StopAsync();
        await session.DisposeAsync();

        Assert.Equal(2, controlClient.Calls.Count); // Open + Stop, no second Stop on dispose
        Assert.Equal(IpcOps.AudioLiveOpen, controlClient.Calls[0].OpId);
        Assert.Equal(IpcOps.AudioLiveStop, controlClient.Calls[1].OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LiveSession_StopAsyncFailure_DisposeAsyncRetriesStop()
    {
        var controlClient = new FakeIpcClient();
        var eventsClient = new FakeIpcClient();
        var gateway = new TwoClientGateway(controlClient, eventsClient);

        controlClient.EnqueueResponse<AudioLiveOpenArgs, AudioLiveOpenResponse>(
            (_, _) => new AudioLiveOpenResponse("session-stop-retry"));
        controlClient.EnqueueException(new InvalidOperationException("stop failed"));
        controlClient.EnqueueResponse<AudioLiveStopArgs, EmptyArgs>((_, _) => new EmptyArgs());
        eventsClient.EnqueueStream<AudioLiveEventsArgs>((opId, _, ct) => FakeIpcClient.AsStream(Array.Empty<IpcMessage>(), ct));

        var sut = new IpcAudioService(gateway);
        var session = await sut.OpenLiveSessionAsync("whisper");

        await Assert.ThrowsAsync<InvalidOperationException>(() => session.StopAsync());
        await session.DisposeAsync();

        Assert.Equal(3, controlClient.Calls.Count);
        Assert.Equal(IpcOps.AudioLiveOpen, controlClient.Calls[0].OpId);
        Assert.Equal(IpcOps.AudioLiveStop, controlClient.Calls[1].OpId);
        Assert.Equal(IpcOps.AudioLiveStop, controlClient.Calls[2].OpId);
        Assert.True(controlClient.Disposed);
        Assert.True(eventsClient.Disposed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task IsLiveSupportedAsync_RoundTripsThroughIpc()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<AudioLiveSupportedArgs, AudioLiveSupportedResponse>(
            (opId, args) =>
            {
                Assert.Equal(IpcOps.AudioLiveSupported, opId);
                Assert.Equal("nemotron", args.AliasOrId);
                return new AudioLiveSupportedResponse(true);
            });
        var sut = new IpcAudioService(new FakeFoundryDaemonGateway(client));

        var supported = await sut.IsLiveSupportedAsync("nemotron");

        Assert.True(supported);
        Assert.Equal(IpcOps.AudioLiveSupported, client.Calls[0].OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task IsLiveSupportedAsync_FalseResponse_PropagatesToCaller()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<AudioLiveSupportedArgs, AudioLiveSupportedResponse>(
            (_, _) => new AudioLiveSupportedResponse(false));
        var sut = new IpcAudioService(new FakeFoundryDaemonGateway(client));

        Assert.False(await sut.IsLiveSupportedAsync("whisper"));
    }

    public static IEnumerable<object[]> FinalTranscriptSequences()
    {
        // Aggregate-only and segment-only result shapes are both valid.
        yield return
        [
            new[]
            {
                Aggregate("aggregate only", sequence: 1),
            },
            "aggregate only",
        ];
        yield return
        [
            new[]
            {
                Segment("first ", isFinal: true, "segment-1", sequence: 1, offsetSeconds: 0),
                Segment("second", isFinal: true, "segment-2", sequence: 2, offsetSeconds: 1),
            },
            "first second",
        ];

        // Repetition at a distinct segment offset is speech, not a duplicate.
        yield return
        [
            new[]
            {
                Segment("go ", isFinal: true, "segment-1", sequence: 1, offsetSeconds: 0),
                Segment("go", isFinal: true, "segment-2", sequence: 2, offsetSeconds: 0.5),
            },
            "go go",
        ];

        // A terminal aggregate may differ only in spacing/punctuation, and a
        // repeated final for the same segment is still a duplicate.
        yield return
        [
            new[]
            {
                Segment("Hello, world!", isFinal: true, "segment-1", sequence: 1, offsetSeconds: 0),
                Aggregate(" Hello, world! ", sequence: 2),
            },
            "Hello, world!",
        ];
        yield return
        [
            new[]
            {
                Segment("duplicate", isFinal: true, "segment-1", sequence: 1, offsetSeconds: 0),
                Segment("duplicate", isFinal: true, "segment-1", sequence: 1, offsetSeconds: 0),
            },
            "duplicate",
        ];
    }

    private static TranscriptionEvent Segment(
        string text,
        bool isFinal,
        string segmentId,
        long sequence,
        double? offsetSeconds = null,
        double? durationSeconds = null) =>
        new()
        {
            Text = text,
            IsFinal = isFinal,
            SegmentId = segmentId,
            Sequence = sequence,
            IsAggregate = false,
            OffsetSeconds = offsetSeconds,
            DurationSeconds = durationSeconds,
        };

    private static TranscriptionEvent Aggregate(
        string text,
        long sequence,
        double? durationSeconds = null) =>
        new()
        {
            Text = text,
            IsFinal = true,
            Sequence = sequence,
            IsAggregate = true,
            DurationSeconds = durationSeconds,
        };

    private static async IAsyncEnumerable<IpcMessage> InfiniteStream(string opId, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        // First frame arrives immediately, then we honor cancellation.
        yield return FakeIpcClient.StreamEvent(opId, new TranscriptionEvent { Text = "x", IsFinal = false }, IpcDtosJsonContext.Default.TranscriptionEvent, "transcript");
        await Task.Delay(Timeout.Infinite, ct);
        yield break;
    }

    /// <summary>
    /// Gateway double that hands out two distinct <see cref="FakeIpcClient"/>
    /// instances — one for each <see cref="IFoundryDaemonGateway.ConnectAsync(CancellationToken)"/>
    /// or <see cref="IFoundryDaemonGateway.TryConnectAsync"/> call — so the
    /// live session test can assert that control and events traffic are
    /// routed onto separate connections.
    /// </summary>
    private sealed class TwoClientGateway : Foundry.DaemonClient.Gateway.IFoundryDaemonGateway
    {
        private readonly Queue<IIpcClient> _clients;

        public TwoClientGateway(params IIpcClient[] clients)
        {
            _clients = new Queue<IIpcClient>(clients);
        }

        public Task<IIpcClient> ConnectAsync(CancellationToken cancellationToken)
            => Task.FromResult(_clients.Dequeue());
        public Task<IIpcClient> ConnectAsync(DaemonSpawnOptions? spawnOptions, CancellationToken cancellationToken)
            => Task.FromResult(_clients.Dequeue());
        public Task<IIpcClient?> TryConnectAsync(CancellationToken cancellationToken)
            => Task.FromResult<IIpcClient?>(_clients.Dequeue());
        public Task EnsureReadyAsync(IIpcClient client, IProgress<DaemonStartupEvent>? startupEventSink, CancellationToken cancellationToken)
            => Task.CompletedTask;
    }
}
