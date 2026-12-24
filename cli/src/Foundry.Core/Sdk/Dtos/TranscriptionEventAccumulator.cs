// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;

namespace Foundry.Core.Sdk.Dtos;

/// <summary>
/// Reconstructs a transcription from ordered SDK segment updates.
/// </summary>
/// <remarks>
/// Segment identity, rather than textual similarity, determines whether an
/// update replaces a partial hypothesis or repeats an already-final segment.
/// Legacy finals without identity metadata use exact offset, duration, and
/// text matches when a start offset is available. Duration alone cannot
/// distinguish repeated callbacks from repeated speech.
/// A terminal aggregate is authoritative and replaces all segment state.
/// </remarks>
public sealed class TranscriptionEventAccumulator
{
    private readonly SortedList<long, SegmentState> _segments = [];
    private readonly Dictionary<string, long> _segmentSequences = new(StringComparer.Ordinal);
    private readonly HashSet<(double Offset, double? Duration, string Text)> _legacyFinals = [];
    private readonly StringBuilder _segmentText = new();
    private string? _cachedText = string.Empty;
    private string? _authoritativeAggregate;
    private long _nextUnsequencedSegment;
    private int _unfinishedSegments;
    private bool _hasSegmentText;
    private long _tailSequence;
    private SegmentState? _tailSegment;
    private string? _cachedSegmentId;
    private long _cachedSegmentSequence;

    /// <summary>Current transcript after applying all events.</summary>
    public string Text => _authoritativeAggregate ?? (_cachedText ??= BuildSegmentText());

    /// <summary>Whether any interim hypothesis remains without a final segment or aggregate.</summary>
    public bool HasUnfinishedSegments =>
        _authoritativeAggregate is null && _unfinishedSegments > 0;

    /// <summary>Clears all accumulated segment and aggregate state.</summary>
    public void Reset()
    {
        _segments.Clear();
        _segmentSequences.Clear();
        _legacyFinals.Clear();
        _segmentText.Clear();
        _cachedText = string.Empty;
        _authoritativeAggregate = null;
        _nextUnsequencedSegment = 0;
        _unfinishedSegments = 0;
        _hasSegmentText = false;
        _tailSequence = 0;
        _tailSegment = null;
        _cachedSegmentId = null;
        _cachedSegmentSequence = 0;
    }

    /// <summary>
    /// Applies a segment update or terminal aggregate to the reconstructed
    /// transcript.
    /// </summary>
    public void Add(TranscriptionEvent transcriptionEvent)
    {
        ArgumentNullException.ThrowIfNull(transcriptionEvent);

        if (transcriptionEvent.IsAggregate)
        {
            if (string.IsNullOrWhiteSpace(transcriptionEvent.Text))
            {
                return;
            }

            // SpeechResultItem text is authoritative, but the SDK may include
            // transport-facing boundary whitespace that is not spoken content.
            _authoritativeAggregate = (transcriptionEvent.Text ?? string.Empty).Trim();
            return;
        }

        // A terminal aggregate closes an utterance. Later segment callbacks
        // cannot supersede its authoritative transcript.
        if (_authoritativeAggregate is not null)
        {
            return;
        }

        if (transcriptionEvent.IsFinal &&
            string.IsNullOrEmpty(transcriptionEvent.SegmentId) &&
            transcriptionEvent.Sequence is null &&
            transcriptionEvent.OffsetSeconds is double offset &&
            !_legacyFinals.Add((
                offset,
                transcriptionEvent.DurationSeconds,
                transcriptionEvent.Text ?? string.Empty)))
        {
            return;
        }

        var sequence = GetSequence(transcriptionEvent);
        SegmentState? existing;
        if (_tailSegment is not null && sequence == _tailSequence)
        {
            existing = _tailSegment;
        }
        else if (_tailSegment is not null && sequence < _tailSequence)
        {
            _segments.TryGetValue(sequence, out existing);
        }
        else
        {
            existing = null;
        }
        if (existing is { IsFinal: true })
        {
            // SDK can repeat final callbacks. The already-final segment wins;
            // do not attempt text-based duplicate detection.
            return;
        }

        var text = transcriptionEvent.Text ?? string.Empty;
        var hasExisting = existing is not null;
        var previousText = existing?.Text ?? string.Empty;
        if (existing is null)
        {
            existing = new SegmentState(text, transcriptionEvent.IsFinal);
            _segments.Add(sequence, existing);
            if (_tailSegment is null || sequence > _tailSequence)
            {
                _tailSequence = sequence;
                _tailSegment = existing;
            }
        }
        else
        {
            existing.Text = text;
            existing.IsFinal = transcriptionEvent.IsFinal;
        }
        if (!hasExisting && !transcriptionEvent.IsFinal)
        {
            _unfinishedSegments++;
        }
        else if (hasExisting && transcriptionEvent.IsFinal)
        {
            _unfinishedSegments--;
        }

        if (hasExisting ? string.Equals(previousText, text, StringComparison.Ordinal) : text.Length == 0)
        {
            return;
        }

        _cachedText = null;
        if (!_hasSegmentText)
        {
            return;
        }

        if (sequence == _tailSequence)
        {
            // Ordered streams only append or revise the current tail.
            if (hasExisting)
            {
                _segmentText.Length -= previousText.Length;
            }
            _segmentText.Append(text);
        }
        else
        {
            // Earlier insertions and corrections still preserve source order.
            _segmentText.Clear();
            foreach (var segment in _segments.Values)
            {
                _segmentText.Append(segment.Text);
            }
        }
    }

    private long GetSequence(TranscriptionEvent transcriptionEvent)
    {
        if (!string.IsNullOrEmpty(transcriptionEvent.SegmentId))
        {
            if (string.Equals(transcriptionEvent.SegmentId, _cachedSegmentId, StringComparison.Ordinal))
            {
                return _cachedSegmentSequence;
            }

            if (!_segmentSequences.TryGetValue(transcriptionEvent.SegmentId, out var sequence))
            {
                sequence = transcriptionEvent.Sequence ?? ++_nextUnsequencedSegment;
                _segmentSequences.Add(transcriptionEvent.SegmentId, sequence);
                _nextUnsequencedSegment = Math.Max(_nextUnsequencedSegment, sequence);
            }
            _cachedSegmentId = transcriptionEvent.SegmentId;
            _cachedSegmentSequence = sequence;
            return sequence;
        }

        if (transcriptionEvent.Sequence is long providedSequence)
        {
            _nextUnsequencedSegment = Math.Max(_nextUnsequencedSegment, providedSequence);
            return providedSequence;
        }

        if (_tailSegment is not null && _tailSequence == _nextUnsequencedSegment)
        {
            if (!_tailSegment.IsFinal)
            {
                return _nextUnsequencedSegment;
            }
        }
        else if (_segments.TryGetValue(_nextUnsequencedSegment, out var current) && !current.IsFinal)
        {
            return _nextUnsequencedSegment;
        }

        return ++_nextUnsequencedSegment;
    }

    private string BuildSegmentText()
    {
        if (!_hasSegmentText)
        {
            foreach (var segment in _segments.Values)
            {
                _segmentText.Append(segment.Text);
            }
            _hasSegmentText = true;
        }
        return _segmentText.ToString();
    }

    private sealed class SegmentState(string text, bool isFinal)
    {
        public string Text { get; set; } = text;
        public bool IsFinal { get; set; } = isFinal;
    }
}
