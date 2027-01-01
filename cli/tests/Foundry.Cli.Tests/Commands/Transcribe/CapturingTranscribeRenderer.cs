// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json.Serialization.Metadata;
using Foundry.Cli.Commands.Transcribe;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Transcribe;

/// <summary>
/// Captures every <see cref="IOutputRenderer"/> + <see cref="ITranscribeRenderer"/>
/// call so tests can assert what the user would have seen without involving
/// Spectre.Console.
/// </summary>
internal sealed class CapturingTranscribeRenderer : ITranscribeRenderer, IOutputRenderer
{
    private readonly TranscriptAccumulator _transcript = new();

    public List<bool> PromptBars { get; } = new();
    public List<(bool SpaceHoldSupported, bool MicSupported)> PromptBarStates { get; } = new();
    public int RecordingStarts { get; private set; }
    public int RecordingStops { get; private set; }
    /// <summary>
    /// Backwards-compat list of just the event TEXTs (in order). Existing
    /// session-level tests assert on this.
    /// </summary>
    public List<string> Updates { get; } = new();
    /// <summary>
    /// Full event capture: every (text, isFinal) tuple in arrival order.
    /// </summary>
    public List<(string Text, bool IsFinal)> Events { get; } = new();
    public List<string> TypedChars { get; } = new();
    public int Backspaces { get; private set; }
    public List<string> TranscribedLines { get; } = new();
    public int Clears { get; private set; }
    public int InputSubmissions { get; private set; }
    public string? LastFinalTranscript { get; private set; }

    public List<string> Successes { get; } = new();
    public List<FoundryException> Errors { get; } = new();
    public List<string> Warnings { get; } = new();
    public List<string> Infos { get; } = new();
    public List<(string Action, string Label, string? Suffix)> ActionHeaders { get; } = new();
    public List<IReadOnlyList<LegendLine>> Legends { get; } = new();
    public List<int> TableRowCounts { get; } = new();
    public List<TranscribeIndicator> IndicatorStarts { get; } = new();
    public int IndicatorStops { get; private set; }

    // ITranscribeRenderer
    public void RenderPromptBar(bool spaceHoldSupported, bool micSupported = true)
    {
        PromptBars.Add(spaceHoldSupported);
        PromptBarStates.Add((spaceHoldSupported, micSupported));
    }
    public void OnRecordingStarted()
    {
        _transcript.Reset();
        RecordingStarts++;
    }

    public void RenderTranscriptEvent(string text, bool isFinal)
    {
        _transcript.AddEvent(text, isFinal, appendInterimDeltas: true);
        Updates.Add(text);
        Events.Add((text, isFinal));
    }

    public void RenderTranscriptEvent(TranscriptionEvent transcriptionEvent)
    {
        ArgumentNullException.ThrowIfNull(transcriptionEvent);
        _transcript.AddEvent(transcriptionEvent);
        Updates.Add(transcriptionEvent.Text);
        Events.Add((transcriptionEvent.Text, transcriptionEvent.IsFinal));
    }

    public void OnRecordingStopped()
    {
        RecordingStops++;
        var trimmed = _transcript.VisibleText.Trim();
        if (trimmed.Length > 0)
        {
            LastFinalTranscript = trimmed;
        }
    }
    public void RenderTypedChar(char c) => TypedChars.Add(c.ToString());
    public void RenderBackspace() => Backspaces++;
    public void OnInputSubmitted() => InputSubmissions++;
    public void RenderTranscribedLine(string text)
    {
        TranscribedLines.Add(text);
        var trimmed = (text ?? string.Empty).Trim();
        if (trimmed.Length > 0)
        {
            LastFinalTranscript = trimmed;
        }
    }
    public void Clear()
    {
        Clears++;
        _transcript.Reset();
        LastFinalTranscript = null;
    }
    public void StartIndicator(TranscribeIndicator indicator) => IndicatorStarts.Add(indicator);
    public void StopIndicator() => IndicatorStops++;

    // IOutputRenderer (status sink)
    public void RenderSuccess(string message) => Successes.Add(message);
    public void RenderError(FoundryException exception) => Errors.Add(exception);
    public void RenderWarning(string message) => Warnings.Add(message);
    public void RenderInfo(string message) => Infos.Add(message);
    public void RenderLegend(IReadOnlyList<LegendLine> lines) => Legends.Add(lines);
    public void RenderActionHeader(string action, string label, string? suffix = null) =>
        ActionHeaders.Add((action, label, suffix));
    public void RenderTable<T>(IEnumerable<T> rows, IReadOnlyList<TableColumn<T>> columns) =>
        TableRowCounts.Add(rows.Count());
    public void RenderJson<T>(T value, JsonTypeInfo<T> typeInfo) { /* unused */ }
    public Task RenderProgressAsync(string description, Func<IProgressReporter, CancellationToken, Task> work, CancellationToken cancellationToken = default)
        => work(new NullProgress(), cancellationToken);

    private sealed class NullProgress : IProgressReporter
    {
        public void Report(double percent, string? status = null) { }
    }
}
