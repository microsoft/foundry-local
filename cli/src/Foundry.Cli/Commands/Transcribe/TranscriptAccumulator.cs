// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Transcribe;

internal sealed class TranscriptAccumulator
{
    private readonly StringBuilder _committedFinals = new();
    private readonly TranscriptionEventAccumulator _normalizedEvents = new();
    private string _currentInterim = string.Empty;
    private bool _hasNormalizedEvents;

    public string VisibleText =>
        _hasNormalizedEvents
            ? _normalizedEvents.Text
            : _committedFinals.Length == 0
            ? _currentInterim
            : (_currentInterim.Length == 0
                ? _committedFinals.ToString()
                : _committedFinals + _currentInterim);

    public void Reset()
    {
        _committedFinals.Clear();
        _normalizedEvents.Reset();
        _currentInterim = string.Empty;
        _hasNormalizedEvents = false;
    }

    public void AddEvent(string? text, bool isFinal, bool appendInterimDeltas)
    {
        _hasNormalizedEvents = false;
        text ??= string.Empty;
        if (isFinal)
        {
            AddFinal(text);
            _currentInterim = string.Empty;
        }
        else
        {
            _currentInterim = appendInterimDeltas
                ? MergeInterimDelta(text)
                : text;
        }
    }

    public void AddEvent(TranscriptionEvent transcriptionEvent)
    {
        ArgumentNullException.ThrowIfNull(transcriptionEvent);

        if (!_hasNormalizedEvents)
        {
            _normalizedEvents.Reset();
            _hasNormalizedEvents = true;
        }

        _normalizedEvents.Add(transcriptionEvent);
    }

    private void AddFinal(string text)
    {
        if (text.Length == 0)
        {
            return;
        }

        if (_committedFinals.Length == 0)
        {
            _committedFinals.Append(text);
            return;
        }

        var existingLength = _committedFinals.Length;
        if (text.Length >= existingLength && StartsWithCommitted(text, existingLength))
        {
            _committedFinals.Clear();
            _committedFinals.Append(text);
        }
        else
        {
            _committedFinals.Append(text);
        }
    }

    private string MergeInterimDelta(string text)
    {
        var committedLength = _committedFinals.Length;
        var candidate = committedLength > 0 && StartsWithCommitted(text, committedLength)
            ? text[committedLength..]
            : text;

        if (candidate.Length == 0)
        {
            return _currentInterim;
        }

        if (_currentInterim.Length == 0)
        {
            return candidate;
        }

        if (candidate.Length >= _currentInterim.Length
            && candidate.StartsWith(_currentInterim, StringComparison.Ordinal))
        {
            return candidate;
        }

        return _currentInterim + candidate;
    }

    private bool StartsWithCommitted(string text, int prefixLength)
    {
        if (prefixLength > text.Length || prefixLength != _committedFinals.Length)
        {
            return false;
        }

        for (var i = 0; i < prefixLength; i++)
        {
            if (text[i] != _committedFinals[i])
            {
                return false;
            }
        }

        return true;
    }
}
