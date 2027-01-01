// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Transcribe;
using Foundry.Cli.Commands.Transcribe.Input;
using Foundry.Core.Errors;
using Foundry.Core.Platform;
using Foundry.Core.Platform.Audio;
using Foundry.Core.Sdk.Dtos;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Transcribe;

[Trait("Category", "Unit")]
public class DictateOnceServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VoiceInput_Eof_FinishesPromptLine(bool voiceMode)
    {
        var console = new TestConsole();
        var renderer = new SpectreTranscribeRenderer(
            console, debounceMs: 0, stayOnLineAfterStop: true);
        var service = new DictateOnceService(
            new FakeAudioService(), new NullMicrophoneCapture(), renderer, Keys(TranscribeKey.Eof));

        if (voiceMode)
        {
            Assert.Null(await service.ReadVoiceModeInputAsync(SpeechModel(), null, CancellationToken.None));
        }
        else
        {
            Assert.Empty(await service.RecordAsync(SpeechModel(), null, CancellationToken.None));
        }

        Assert.EndsWith("\n", console.Output);
    }

    [Fact]
    public async Task RecordAsync_LiveSupported_ReturnsCollectedTranscript()
    {
        var renderer = new CapturingTranscribeRenderer();
        var audio = new FakeAudioService { LiveSupported = true };
        audio.LiveEvents.Add(new TranscriptionEvent { Text = "hello ", IsFinal = false });
        audio.LiveEvents.Add(new TranscriptionEvent { Text = "hello world", IsFinal = true });
        var keys = Keys(TranscribeKey.SpaceDown, TranscribeKey.SpaceUp);
        var service = new DictateOnceService(audio, new NullMicrophoneCapture(), renderer, keys);

        var transcript = await service.RecordAsync(SpeechModel(), null, CancellationToken.None);

        Assert.Equal("hello world", transcript);
        Assert.Equal(1, renderer.RecordingStarts);
        Assert.Equal(1, renderer.RecordingStops);
        Assert.Equal(new[] { "hello ", "hello world" }, renderer.Updates);
        Assert.Single(audio.IsLiveSupportedCalls);
    }

    [Fact]
    public async Task RecordAsync_FileMode_ReturnsTranscribeFileResult()
    {
        var renderer = new CapturingTranscribeRenderer();
        var audio = new FakeAudioService
        {
            LiveSupported = false,
            TranscribeFileResult = new TranscriptionResult { Text = "file transcript" },
        };
        var service = new DictateOnceService(
            audio,
            new NullMicrophoneCapture(),
            renderer,
            Keys(TranscribeKey.SpaceDown, TranscribeKey.SpaceUp, TranscribeKey.Enter));

        var transcript = await service.RecordAsync(SpeechModel(), "en", CancellationToken.None);

        Assert.Equal("file transcript", transcript);
        Assert.Single(audio.TranscribeFileCalls);
    }

    [Fact]
    public async Task RecordAsync_WithoutKeyUpSupport_ThrowsFriendlyError()
    {
        var service = new DictateOnceService(
            new FakeAudioService(),
            new NullMicrophoneCapture(),
            new CapturingTranscribeRenderer(),
            new ScriptedKeyEventReader(supportsKeyUp: false));

        var ex = await Assert.ThrowsAsync<FoundryException>(
            () => service.RecordAsync(SpeechModel(), null, CancellationToken.None));

        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("press-and-hold Space", ex.Message);
    }

    [Fact]
    public async Task ReadVoiceModeInputAsync_SpaceAtEmptyPromptRecords()
    {
        var renderer = new CapturingTranscribeRenderer();
        var audio = new FakeAudioService
        {
            LiveSupported = false,
            TranscribeFileResult = new TranscriptionResult { Text = "voice prompt" },
        };
        var service = new DictateOnceService(
            audio,
            new NullMicrophoneCapture(),
            renderer,
            Keys(TranscribeKey.SpaceDown, TranscribeKey.SpaceUp, TranscribeKey.Enter));

        var input = await service.ReadVoiceModeInputAsync(SpeechModel(), null, CancellationToken.None);

        Assert.Equal("voice prompt", input);
        Assert.Equal(1, renderer.RecordingStarts);
        Assert.Equal(1, renderer.RecordingStops);
    }

    [Fact]
    public async Task ReadVoiceModeInputAsync_AllowsEditingTranscriptBeforeEnter()
    {
        var renderer = new CapturingTranscribeRenderer();
        var audio = new FakeAudioService
        {
            LiveSupported = false,
            TranscribeFileResult = new TranscriptionResult { Text = "voice prompt" },
        };
        var service = new DictateOnceService(
            audio,
            new NullMicrophoneCapture(),
            renderer,
            Keys(
                TranscribeKey.SpaceDown,
                TranscribeKey.SpaceUp,
                TranscribeKey.Backspace,
                TranscribeKey.Char('!'),
                TranscribeKey.Enter));

        var input = await service.ReadVoiceModeInputAsync(SpeechModel(), null, CancellationToken.None);

        Assert.Equal("voice promp!", input);
    }

    [Fact]
    public async Task ReadVoiceModeInputAsync_TypedLineCanContainSpaces()
    {
        var keys = Keys(
            TranscribeKey.Char('h'),
            TranscribeKey.Char('i'),
            TranscribeKey.SpaceDown,
            TranscribeKey.SpaceUp,
            TranscribeKey.Char('t'),
            TranscribeKey.Char('h'),
            TranscribeKey.Char('e'),
            TranscribeKey.Char('r'),
            TranscribeKey.Char('e'),
            TranscribeKey.Enter);
        var service = new DictateOnceService(
            new FakeAudioService(),
            new NullMicrophoneCapture(),
            new CapturingTranscribeRenderer(),
            keys);

        var input = await service.ReadVoiceModeInputAsync(SpeechModel(), null, CancellationToken.None);

        Assert.Equal("hi there", input);
    }

    private static ScriptedKeyEventReader Keys(params TranscribeKey[] keys)
    {
        var reader = new ScriptedKeyEventReader(supportsKeyUp: true);
        foreach (var key in keys)
        {
            reader.Enqueue(key);
        }

        return reader;
    }

    private static ModelDetail SpeechModel() => new()
    {
        Alias = "whisper",
        Id = "whisper-id",
        DisplayName = "Whisper",
        Type = ModelType.Speech,
        Device = DeviceKind.Cpu,
        Cached = true,
    };

    private sealed class NullMicrophoneCapture : IMicrophoneCapture
    {
        public bool IsSupported => true;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> StartAsync(
            MicrophoneCaptureFormat format,
            int chunkMilliseconds,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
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
}
