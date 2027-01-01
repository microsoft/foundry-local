// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Transcribe;
using Foundry.Cli.Commands.Transcribe.Input;
using Foundry.Cli.Commands.Transcribe.Slash;
using Foundry.Core.Platform.Audio;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using NSubstitute;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Transcribe;

[Trait("Category", "Unit")]
public class TranscribeSessionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EofOrCancel_FinishesUnsubmittedPromptLine(bool cancel)
    {
        var console = new TestConsole();
        var renderer = new SpectreTranscribeRenderer(console);
        var keys = new ScriptedKeyEventReader(supportsKeyUp: false);
        keys.EnqueueChars("/unfinished");
        keys.Enqueue(cancel ? TranscribeKey.Cancel : TranscribeKey.Eof);
        var session = NewSession(new CapturingTranscribeRenderer(), new FakeAudioService(), keys,
            inputRenderer: renderer);

        await session.RunAsync(CancellationToken.None);

        Assert.EndsWith("\n", console.Output);
    }

    [Fact]
    public async Task SpaceHoldCycle_RendersPromptStartsDeltasAndRepaints()
    {
        var renderer = new CapturingTranscribeRenderer();
        var audio = new FakeAudioService();
        audio.LiveEvents.Add(new TranscriptionEvent { Text = "hello ", IsFinal = false });
        audio.LiveEvents.Add(new TranscriptionEvent { Text = "world", IsFinal = true });

        var keys = new ScriptedKeyEventReader(supportsKeyUp: true);
        keys.Enqueue(TranscribeKey.SpaceDown);
        keys.Enqueue(TranscribeKey.SpaceUp);
        keys.Enqueue(TranscribeKey.Eof);

        var session = NewSession(renderer, audio, keys);

        await session.RunAsync(CancellationToken.None);

        // Initial prompt bar + repaint after stop.
        Assert.Equal(2, renderer.PromptBars.Count);
        Assert.All(renderer.PromptBars, b => Assert.True(b));
        Assert.Equal(1, renderer.RecordingStarts);
        Assert.Equal(1, renderer.RecordingStops);
        // Both events are surfaced as dim-grey deltas while held; the
        // renderer (not the pipeline) decides how to promote them.
        Assert.Equal(new[] { "hello ", "world" }, renderer.Updates);
        Assert.Equal("world", renderer.LastFinalTranscript);
    }

    [Fact]
    public async Task SpaceHoldCycle_PromotesAuthoritativeAggregateToFinalTranscriptAndStopsOnce()
    {
        var renderer = new CapturingTranscribeRenderer();
        var audio = new FakeAudioService();
        audio.LiveEvents.AddRange(
        [
            Segment("I like", isFinal: false, "segment-1", sequence: 1),
            Segment("I like pizza", isFinal: false, "segment-1", sequence: 1),
            Segment("I like pizza", isFinal: true, "segment-1", sequence: 1, offsetSeconds: 0, durationSeconds: 1.1),
            Aggregate("I like pizza", sequence: 2, durationSeconds: 1.1),
        ]);

        var keys = new ScriptedKeyEventReader(supportsKeyUp: true);
        keys.Enqueue(TranscribeKey.SpaceDown);
        keys.Enqueue(TranscribeKey.SpaceUp);
        keys.Enqueue(TranscribeKey.Eof);
        var session = NewSession(renderer, audio, keys);

        await session.RunAsync(CancellationToken.None);

        // The renderer contract is a stable final transcript. The pipeline
        // may legitimately forward interim updates, so callback count is not
        // part of this renderer-level assertion.
        Assert.Equal("I like pizza", renderer.LastFinalTranscript);
        Assert.Equal(1, audio.LiveStopCalls);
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

    [Fact]
    public async Task TenSpaceDownsWithoutSpaceUp_StartExactlyOneRecording()
    {
        var renderer = new CapturingTranscribeRenderer();
        var audio = new FakeAudioService();

        var keys = new ScriptedKeyEventReader(supportsKeyUp: true);
        for (var i = 0; i < 10; i++)
        {
            keys.Enqueue(TranscribeKey.SpaceDown);
        }
        keys.Enqueue(TranscribeKey.SpaceUp);
        keys.Enqueue(TranscribeKey.Eof);

        var session = NewSession(renderer, audio, keys);

        await session.RunAsync(CancellationToken.None);

        Assert.Equal(1, renderer.RecordingStarts);
        Assert.Equal(1, renderer.RecordingStops);
    }

    [Fact]
    public async Task SlashExitAfterRecordingCycle_ExitsCleanly()
    {
        var renderer = new CapturingTranscribeRenderer();
        var audio = new FakeAudioService();

        var keys = new ScriptedKeyEventReader(supportsKeyUp: true);
        keys.Enqueue(TranscribeKey.SpaceDown);
        keys.Enqueue(TranscribeKey.SpaceUp);
        keys.EnqueueChars("/exit");
        keys.Enqueue(TranscribeKey.Enter);

        var session = NewSession(renderer, audio, keys);

        var iterations = await session.RunAsync(CancellationToken.None);

        Assert.True(iterations > 0);
        Assert.Equal(1, renderer.RecordingStops);
    }

    [Fact]
    public async Task WhitespaceLengthPostProcess_DoesNotEndInteractiveSession()
    {
        var renderer = new CapturingTranscribeRenderer();
        renderer.RenderTranscribedLine("transcript");
        var audio = new FakeAudioService();
        var chat = new FakeChatService();
        chat.Session.EnqueueResponseWithFinishReason("length", " \r\n");
        var keys = new ScriptedKeyEventReader(supportsKeyUp: false);
        keys.EnqueueChars("/summarize");
        keys.Enqueue(TranscribeKey.Enter);
        keys.EnqueueChars("/help");
        keys.Enqueue(TranscribeKey.Enter);
        keys.EnqueueChars("/exit");
        keys.Enqueue(TranscribeKey.Enter);

        var router = new TranscribeSlashCommandRouter()
            .Register(new SummarizeSlashCommand())
            .Register(new HelpSlashCommand())
            .Register(new ExitSlashCommand());
        var speechModel = new ModelDetail
        {
            Alias = "whisper",
            Id = "whisper-cpu",
            DisplayName = "Whisper",
            Type = ModelType.Speech,
        };
        var chatModel = new ModelDetail
        {
            Alias = "phi-4",
            Id = "phi-4-cpu",
            DisplayName = "Phi-4",
            Type = ModelType.Chat,
        };
        var postProcess = new TranscribePostProcessServices(
            Substitute.For<IModelCatalogService>(),
            Substitute.For<IPromptService>(),
            chat,
            new TestConsole(),
            (_, _) => Task.CompletedTask,
            _ => Substitute.For<IDisposable>());
        var context = new TranscribeSessionContext(
            speechModel,
            audio,
            renderer,
            renderer,
            router,
            new RecordingController(),
            language: null,
            postProcess: postProcess,
            micSupported: true);
        context.PostProcessChatModel = chatModel;
        var session = new TranscribeSession(context, keys, new NullMicrophoneCapture());

        var iterations = await session.RunAsync(CancellationToken.None);

        Assert.True(iterations > 3);
        var error = Assert.Single(renderer.Errors);
        Assert.Equal(Foundry.Core.Errors.ErrorCode.GenerationLimit, error.ErrorCode);
        Assert.NotEmpty(renderer.TableRowCounts);
        Assert.Single(chat.Session.Calls);
    }

    [Fact]
    public async Task SlashFallback_RendersFallbackPlaceholderAndDrivesPipeline()
    {
        var renderer = new CapturingTranscribeRenderer();
        var audio = new FakeAudioService();
        audio.LiveEvents.Add(new TranscriptionEvent { Text = "abc", IsFinal = true });

        var keys = new ScriptedKeyEventReader(supportsKeyUp: false);
        keys.EnqueueChars("/record");
        keys.Enqueue(TranscribeKey.Enter);
        keys.EnqueueChars("/stop");
        keys.Enqueue(TranscribeKey.Enter);
        keys.EnqueueChars("/exit");
        keys.Enqueue(TranscribeKey.Enter);

        var session = NewSession(renderer, audio, keys);

        await session.RunAsync(CancellationToken.None);

        // Every prompt bar in this test was painted in fallback (no space-hold) mode.
        Assert.NotEmpty(renderer.PromptBars);
        Assert.All(renderer.PromptBars, b => Assert.False(b));
        Assert.Equal(1, renderer.RecordingStarts);
        Assert.Equal(1, renderer.RecordingStops);
        Assert.Contains("abc", renderer.Updates);
    }

    [Fact]
    public async Task SlashCommandWhileRecording_DoesNotStartSecondRecording()
    {
        var renderer = new CapturingTranscribeRenderer();
        var audio = new FakeAudioService();
        audio.LiveEvents.Add(new TranscriptionEvent { Text = "abc", IsFinal = true });

        var keys = new ScriptedKeyEventReader(supportsKeyUp: false);
        keys.EnqueueChars("/record");
        keys.Enqueue(TranscribeKey.Enter);
        keys.EnqueueChars("/help");
        keys.Enqueue(TranscribeKey.Enter);
        keys.EnqueueChars("/stop");
        keys.Enqueue(TranscribeKey.Enter);
        keys.EnqueueChars("/exit");
        keys.Enqueue(TranscribeKey.Enter);

        var session = NewSession(renderer, audio, keys);

        await session.RunAsync(CancellationToken.None);

        Assert.Equal(1, renderer.RecordingStarts);
        Assert.Equal(1, renderer.RecordingStops);
        Assert.Single(audio.OpenLiveSessionCalls);
        Assert.Contains(renderer.TableRowCounts, count => count > 0);
    }

    [Fact]
    public async Task SpaceDown_OnlyHonoredWhenReaderSupportsKeyUp()
    {
        var renderer = new CapturingTranscribeRenderer();
        var audio = new FakeAudioService();

        var keys = new ScriptedKeyEventReader(supportsKeyUp: false);
        keys.Enqueue(TranscribeKey.SpaceDown);
        keys.Enqueue(TranscribeKey.Eof);

        var session = NewSession(renderer, audio, keys);
        await session.RunAsync(CancellationToken.None);

        Assert.Equal(0, renderer.RecordingStarts);
    }

    [Fact]
    public async Task UnsupportedMic_RendersFileOnlyPromptAndIgnoresSpaceRecording()
    {
        var renderer = new CapturingTranscribeRenderer();
        var audio = new FakeAudioService();

        var keys = new ScriptedKeyEventReader(supportsKeyUp: true);
        keys.Enqueue(TranscribeKey.SpaceDown);
        keys.Enqueue(TranscribeKey.SpaceUp);
        keys.Enqueue(TranscribeKey.Eof);

        var session = NewSession(renderer, audio, keys, new UnsupportedMicCapture());

        await session.RunAsync(CancellationToken.None);

        Assert.NotEmpty(renderer.PromptBarStates);
        Assert.All(renderer.PromptBarStates, state =>
        {
            Assert.False(state.SpaceHoldSupported);
            Assert.False(state.MicSupported);
        });
        Assert.Equal(0, renderer.RecordingStarts);
    }

    /// <summary>
    /// Regression: typing a slash command with spaces in the argument
    /// (e.g. <c>/ask refine the grammar</c>) must NOT trigger a recording
    /// when the first space is hit. Space is the push-to-talk trigger
    /// only when the input bar is empty.
    /// </summary>
    [Fact]
    public async Task SpaceDown_AfterTypedChars_AppendsLiteralSpaceInsteadOfRecording()
    {
        var renderer = new CapturingTranscribeRenderer();
        var audio = new FakeAudioService();

        var keys = new ScriptedKeyEventReader(supportsKeyUp: true);
        // Type `/ask` then SpaceDown — should append a literal ' ' to the
        // typed buffer, not start a recording.
        foreach (var c in "/ask") keys.Enqueue(TranscribeKey.Char(c));
        keys.Enqueue(TranscribeKey.SpaceDown);
        keys.Enqueue(TranscribeKey.SpaceUp);
        foreach (var c in "hi") keys.Enqueue(TranscribeKey.Char(c));
        keys.Enqueue(TranscribeKey.Eof);

        var session = NewSession(renderer, audio, keys);
        await session.RunAsync(CancellationToken.None);

        Assert.Equal(0, renderer.RecordingStarts);
        Assert.Equal(0, renderer.RecordingStops);
        // The literal space was rendered as a typed char.
        Assert.Contains(" ", renderer.TypedChars);
    }

    [Fact]
    public async Task IsLiveSupportedTrue_RoutesThroughOpenLiveSession()
    {
        var renderer = new CapturingTranscribeRenderer();
        var audio = new FakeAudioService { LiveSupported = true };
        audio.LiveEvents.Add(new TranscriptionEvent { Text = "hi", IsFinal = true });

        var keys = new ScriptedKeyEventReader(supportsKeyUp: true);
        keys.Enqueue(TranscribeKey.SpaceDown);
        keys.Enqueue(TranscribeKey.SpaceUp);
        keys.Enqueue(TranscribeKey.Eof);

        var session = NewSession(renderer, audio, keys, liveSupported: true);
        await session.RunAsync(CancellationToken.None);

        // The session itself no longer probes — the probe is hoisted to
        // RunTranscribeSessionAsync and the resolved bool is passed in via
        // TranscribeSessionContext.LiveSupported. Live path: dim-grey
        // deltas surfaced via RenderTranscriptUpdate.
        Assert.Empty(audio.IsLiveSupportedCalls);
        Assert.Contains("hi", renderer.Updates);
        Assert.Empty(audio.TranscribeFileCalls);
    }

    [Fact]
    public async Task IsLiveSupportedFalse_RoutesThroughStreamFile()
    {
        var renderer = new CapturingTranscribeRenderer();
        var audio = new FakeAudioService { LiveSupported = false };
        audio.TranscribeFileResult = new TranscriptionResult { Text = "from file" };

        var keys = new ScriptedKeyEventReader(supportsKeyUp: true);
        keys.Enqueue(TranscribeKey.SpaceDown);
        keys.Enqueue(TranscribeKey.SpaceUp);
        keys.Enqueue(TranscribeKey.Eof);

        var session = NewSession(renderer, audio, keys, liveSupported: false);
        await session.RunAsync(CancellationToken.None);

        Assert.Empty(audio.IsLiveSupportedCalls);
        Assert.Single(audio.TranscribeFileCalls);
        // The file-mode pipeline now uses animated indicators for the
        // recording and transcribing phases. Final transcript text still
        // flows through the REPLACE-semantic transcript slot.
        Assert.Contains(TranscribeIndicator.Recording, renderer.IndicatorStarts);
        Assert.Contains(TranscribeIndicator.Transcribing, renderer.IndicatorStarts);
        Assert.Contains("from file", renderer.Updates);
    }

    private static TranscribeSession NewSession(
        CapturingTranscribeRenderer renderer,
        FakeAudioService audio,
        ScriptedKeyEventReader keys,
        IMicrophoneCapture? mic = null,
        bool liveSupported = true,
        ITranscribeRenderer? inputRenderer = null)
    {
        var router = new TranscribeSlashCommandRouter()
            .Register(new HelpSlashCommand())
            .Register(new ExitSlashCommand())
            .Register(new ClearSlashCommand())
            .Register(new AddSlashCommand(_ => false))
            .Register(new RecordSlashCommand())
            .Register(new StopSlashCommand());

        var detail = new ModelDetail
        {
            Alias = "nemotron-streaming",
            Id = "nemotron-streaming-id",
            DisplayName = "Nemotron Streaming",
            Type = ModelType.Speech,
        };
        var controller = new RecordingController();
        var ctx = new TranscribeSessionContext(
            detail, audio, inputRenderer ?? renderer, renderer, router, controller,
            language: null, postProcess: null, micSupported: true, liveSupported: liveSupported);
        return new TranscribeSession(ctx, keys, mic ?? new NullMicrophoneCapture());
    }

    /// <summary>
    /// Test double for <see cref="IMicrophoneCapture"/>. Yields no chunks
    /// and completes immediately on cancellation so the session's
    /// recording task drains as soon as Stop is signalled. Real audio is
    /// out of scope for the input-loop unit tests.
    /// </summary>
    private sealed class NullMicrophoneCapture : IMicrophoneCapture
    {
        public bool IsSupported => true;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> StartAsync(
            MicrophoneCaptureFormat format,
            int chunkMilliseconds,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            // Wait for cancellation, then complete with no chunks. Tests
            // that need synthetic audio should use a richer fake.
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class UnsupportedMicCapture : IMicrophoneCapture
    {
        public bool IsSupported => false;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> StartAsync(
            MicrophoneCaptureFormat format,
            int chunkMilliseconds,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            throw new InvalidOperationException("mic unavailable");
#pragma warning disable CS0162
            yield break;
#pragma warning restore CS0162
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
