// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using Foundry.Cli.Commands.Transcribe.Input;
using Foundry.Core.Errors;
using Foundry.Core.Platform.Audio;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Transcribe;

internal sealed class DictateOnceService
{
    private readonly IAudioService _audio;
    private readonly IMicrophoneCapture _mic;
    private readonly ITranscribeRenderer _renderer;
    private readonly IKeyEventReader _keys;

    public DictateOnceService(
        IAudioService audio,
        IMicrophoneCapture mic,
        ITranscribeRenderer renderer,
        IKeyEventReader keys)
    {
        ArgumentNullException.ThrowIfNull(audio);
        ArgumentNullException.ThrowIfNull(mic);
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(keys);
        _audio = audio;
        _mic = mic;
        _renderer = renderer;
        _keys = keys;
    }

    public async Task<string> RecordAsync(
        ModelDetail speechModel,
        string? language,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(speechModel);

        if (!_keys.SupportsKeyUp)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "Voice input requires a terminal that supports press-and-hold Space recording.",
                hint: "Run 'foundry transcribe' for the typed /record and /stop fallback, or use '/add <path>' there to transcribe an audio file instead.");
        }

        if (!_mic.IsSupported)
        {
            throw MicrophoneUnsupportedMessages.CreateException(MicrophoneUnsupportedHint.AddFile);
        }

        var liveSupported = await GetLiveSupportedAsync(speechModel.Id, cancellationToken).ConfigureAwait(false);
        var collectingRenderer = new CollectingTranscribeRenderer(_renderer);

        await using var broker = new MicCaptureBroker(_mic, MicrophoneCaptureFormat.Pcm16kHz16BitMono, 100);
        broker.Start(cancellationToken);

        _renderer.RenderPromptBar(spaceHoldSupported: true);

        Task? recordingTask = null;
        CancellationTokenSource? stopCts = null;
        CancellationTokenSource? abortCts = null;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var key = await _keys.ReadAsync(cancellationToken).ConfigureAwait(false);
                switch (key.Kind)
                {
                    case TranscribeKeyKind.SpaceDown:
                        if (recordingTask is null)
                        {
                            _renderer.OnRecordingStarted();
                            try
                            {
                                (recordingTask, stopCts, abortCts) = StartRecording(
                                    broker,
                                    collectingRenderer,
                                    speechModel.Id,
                                    language,
                                    liveSupported,
                                    cancellationToken);
                            }
                            catch
                            {
                                _renderer.OnRecordingStopped();
                                throw;
                            }
                        }
                        break;

                    case TranscribeKeyKind.SpaceUp:
                        if (recordingTask is not null)
                        {
                            stopCts?.Cancel();
                            try
                            {
                                await AwaitRecordingAsync(recordingTask, abortCts).ConfigureAwait(false);
                            }
                            finally
                            {
                                _renderer.OnRecordingStopped();
                            }
                            return collectingRenderer.Transcript.Trim();
                        }
                        break;

                    case TranscribeKeyKind.Escape:
                    case TranscribeKeyKind.Cancel:
                        if (recordingTask is not null)
                        {
                            abortCts?.Cancel();
                            try
                            {
                                await AwaitRecordingAsync(recordingTask, abortCts).ConfigureAwait(false);
                            }
                            finally
                            {
                                _renderer.OnRecordingStopped();
                            }
                        }
                        return string.Empty;

                    case TranscribeKeyKind.Eof:
                        return string.Empty;
                }
            }
        }
        finally
        {
            try
            {
                if (recordingTask is not null && abortCts is not null && !recordingTask.IsCompleted)
                {
                    abortCts.Cancel();
                    await AwaitRecordingAsync(recordingTask, abortCts).ConfigureAwait(false);
                }

                stopCts?.Dispose();
                abortCts?.Dispose();
            }
            finally
            {
                _renderer.EndInput();
            }
        }

        return string.Empty;
    }

    public async Task<string?> ReadVoiceModeInputAsync(
        ModelDetail speechModel,
        string? language,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(speechModel);

        if (!_keys.SupportsKeyUp)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "Voice mode requires a terminal that supports press-and-hold Space recording.",
                hint: "Use '/voice off' to return to normal typing.");
        }

        if (!_mic.IsSupported)
        {
            throw MicrophoneUnsupportedMessages.CreateException(MicrophoneUnsupportedHint.VoiceOff);
        }

        var liveSupported = await GetLiveSupportedAsync(speechModel.Id, cancellationToken).ConfigureAwait(false);
        var collectingRenderer = new CollectingTranscribeRenderer(_renderer);
        var typed = new StringBuilder();

        await using var broker = new MicCaptureBroker(_mic, MicrophoneCaptureFormat.Pcm16kHz16BitMono, 100);
        broker.Start(cancellationToken);
        _renderer.RenderPromptBar(spaceHoldSupported: true);

        Task? recordingTask = null;
        CancellationTokenSource? stopCts = null;
        CancellationTokenSource? abortCts = null;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var key = await _keys.ReadAsync(cancellationToken).ConfigureAwait(false);
                switch (key.Kind)
                {
                    case TranscribeKeyKind.SpaceDown:
                        if (recordingTask is null && typed.Length == 0)
                        {
                            _renderer.OnRecordingStarted();
                            try
                            {
                                (recordingTask, stopCts, abortCts) = StartRecording(
                                    broker,
                                    collectingRenderer,
                                    speechModel.Id,
                                    language,
                                    liveSupported,
                                    cancellationToken);
                            }
                            catch
                            {
                                _renderer.OnRecordingStopped();
                                throw;
                            }
                        }
                        else if (recordingTask is null)
                        {
                            // Voice mode only records from an empty prompt; once
                            // text exists, Space stays available for normal edits.
                            typed.Append(' ');
                            _renderer.RenderTypedChar(' ');
                        }
                        break;

                    case TranscribeKeyKind.SpaceUp:
                        if (recordingTask is not null)
                        {
                            stopCts?.Cancel();
                            try
                            {
                                await AwaitRecordingAsync(recordingTask, abortCts).ConfigureAwait(false);
                            }
                            finally
                            {
                                _renderer.OnRecordingStopped();
                            }

                            var transcript = collectingRenderer.Transcript.Trim();
                            recordingTask = null;
                            stopCts?.Dispose();
                            abortCts?.Dispose();
                            stopCts = null;
                            abortCts = null;
                            if (transcript.Length > 0)
                            {
                                typed.Clear();
                                typed.Append(transcript);
                            }
                        }
                        break;

                    case TranscribeKeyKind.Char:
                        if (recordingTask is null)
                        {
                            typed.Append(key.KeyChar);
                            _renderer.RenderTypedChar(key.KeyChar);
                        }
                        break;

                    case TranscribeKeyKind.Backspace:
                        if (recordingTask is null && typed.Length > 0)
                        {
                            typed.Length--;
                            _renderer.RenderBackspace();
                        }
                        break;

                    case TranscribeKeyKind.Enter:
                        if (recordingTask is null && typed.Length > 0)
                        {
                            _renderer.OnInputSubmitted();
                            return typed.ToString();
                        }
                        break;

                    case TranscribeKeyKind.Escape:
                        if (recordingTask is not null)
                        {
                            abortCts?.Cancel();
                            try
                            {
                                await AwaitRecordingAsync(recordingTask, abortCts).ConfigureAwait(false);
                            }
                            finally
                            {
                                _renderer.OnRecordingStopped();
                            }
                            recordingTask = null;
                            stopCts?.Dispose();
                            abortCts?.Dispose();
                            stopCts = null;
                            abortCts = null;
                            return string.Empty;
                        }
                        break;

                    case TranscribeKeyKind.Cancel:
                    case TranscribeKeyKind.Eof:
                        return null;
                }
            }
        }
        finally
        {
            try
            {
                if (recordingTask is not null && abortCts is not null && !recordingTask.IsCompleted)
                {
                    abortCts.Cancel();
                    await AwaitRecordingAsync(recordingTask, abortCts).ConfigureAwait(false);
                }

                stopCts?.Dispose();
                abortCts?.Dispose();
            }
            finally
            {
                _renderer.EndInput();
            }
        }

        return null;
    }

    private async Task<bool> GetLiveSupportedAsync(string modelId, CancellationToken cancellationToken)
    {
        try
        {
            return await _audio.IsLiveSupportedAsync(modelId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (FoundryException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Failed to determine transcription mode for model '{modelId}': {ex.Message}",
                hint: "This model may not support transcription. Try another speech model.",
                innerException: ex);
        }
    }

    private (Task Task, CancellationTokenSource StopCts, CancellationTokenSource AbortCts) StartRecording(
        MicCaptureBroker broker,
        ITranscribeRenderer renderer,
        string modelId,
        string? language,
        bool liveSupported,
        CancellationToken outer)
    {
        var stopCts = CancellationTokenSource.CreateLinkedTokenSource(outer);
        var abortCts = CancellationTokenSource.CreateLinkedTokenSource(outer);

        IAsyncEnumerable<ReadOnlyMemory<byte>> chunks;
        try
        {
            chunks = broker.BeginRecording(abortCts.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            stopCts.Dispose();
            abortCts.Dispose();
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Microphone is unavailable: {ex.Message}",
                hint: "Check that a microphone is connected and that the app has microphone permission.",
                innerException: ex);
        }

        var task = Task.Run(async () =>
        {
            try
            {
                if (liveSupported)
                {
                    await using var live = await _audio.OpenLiveSessionAsync(
                        modelId, language, abortCts.Token).ConfigureAwait(false);
                    await RecordingPipeline.RunLiveAsync(
                        live, chunks, renderer, stopCts.Token, abortCts.Token).ConfigureAwait(false);
                }
                else
                {
                    await RecordingPipeline.RunFileAsync(
                        _audio, modelId, language, chunks, renderer, stopCts.Token, abortCts.Token).ConfigureAwait(false);
                }
            }
            finally
            {
                broker.EndRecording();
            }
        }, abortCts.Token);

        return (task, stopCts, abortCts);
    }

    private static async Task AwaitRecordingAsync(Task recordingTask, CancellationTokenSource? abortCts)
    {
        try
        {
            await recordingTask.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (abortCts?.IsCancellationRequested == true)
        {
        }
        catch (FoundryException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Recording failed: {ex.Message}",
                innerException: ex);
        }
    }
}
