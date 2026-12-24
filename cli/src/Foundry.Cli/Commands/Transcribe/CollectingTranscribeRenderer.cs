// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Transcribe;

internal sealed class CollectingTranscribeRenderer : ITranscribeRenderer
{
    private readonly ITranscribeRenderer _inner;
    private readonly TranscriptAccumulator _transcript = new();

    public CollectingTranscribeRenderer(ITranscribeRenderer inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
    }

    public string Transcript => _transcript.VisibleText;

    public string? LastFinalTranscript => _inner.LastFinalTranscript;

    public void RenderPromptBar(bool spaceHoldSupported, bool micSupported = true) =>
        _inner.RenderPromptBar(spaceHoldSupported, micSupported);

    public void OnRecordingStarted()
    {
        _transcript.Reset();
        _inner.OnRecordingStarted();
    }

    public void RenderTranscriptEvent(string text, bool isFinal)
    {
        _transcript.AddEvent(text, isFinal, appendInterimDeltas: true);
        _inner.RenderTranscriptEvent(text, isFinal);
    }

    public void RenderTranscriptEvent(TranscriptionEvent transcriptionEvent)
    {
        ArgumentNullException.ThrowIfNull(transcriptionEvent);
        _transcript.AddEvent(transcriptionEvent);
        _inner.RenderTranscriptEvent(transcriptionEvent);
    }

    public void OnRecordingStopped() => _inner.OnRecordingStopped();

    public void RenderTypedChar(char c) => _inner.RenderTypedChar(c);

    public void RenderBackspace() => _inner.RenderBackspace();

    public void OnInputSubmitted() => _inner.OnInputSubmitted();
    public void EndInput() => _inner.EndInput();

    public void RenderTranscribedLine(string text) => _inner.RenderTranscribedLine(text);

    public void Clear()
    {
        _transcript.Reset();
        _inner.Clear();
    }

    public void StartIndicator(TranscribeIndicator indicator) => _inner.StartIndicator(indicator);

    public void StopIndicator() => _inner.StopIndicator();

}
