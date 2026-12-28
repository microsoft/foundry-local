// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using Foundry.Core.Errors;

namespace Foundry.Core.LocalIndex;

internal static class TextChunker
{
    internal const int MaximumInputBytes = 1024;

    internal static IReadOnlyList<TextPassage> Split(
        string text, int maximumBytes, int overlapBytes = 0, CancellationToken cancellationToken = default)
    {
        if (maximumBytes < 4 || overlapBytes < 0 || overlapBytes >= maximumBytes)
        {
            throw new FoundryException(ErrorCode.InvalidArgument,
                "Chunk input must allow at least 4 UTF-8 bytes; overlap must be nonnegative and smaller than the input budget.");
        }
        var passages = new List<TextPassage>();
        var start = 0;
        var line = 1;
        var previousEnd = 0;
        var overlapLimit = Math.Min(overlapBytes, maximumBytes - 4);
        while (start < text.Length)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var end = start;
            var bytes = 0;
            var lastNewline = -1;
            while (end < text.Length)
            {
                var rune = Rune.GetRuneAt(text, end);
                if (bytes + rune.Utf8SequenceLength > maximumBytes)
                {
                    break;
                }
                bytes += rune.Utf8SequenceLength;
                if (rune.Value == '\n')
                {
                    lastNewline = end;
                }
                end += rune.Utf16SequenceLength;
            }
            if (end < text.Length && lastNewline >= start && lastNewline + 1 > previousEnd)
            {
                end = lastNewline + 1;
            }
            var raw = text[start..end];
            var content = raw.TrimEnd('\n');
            var hasContent = !string.IsNullOrWhiteSpace(content);
            if (hasContent)
            {
                if (passages.Count == 10000)
                {
                    throw new FoundryException(ErrorCode.InvalidArgument,
                        "The index exceeds the 10,000-passage limit.", "Increase chunk size, reduce overlap, or select fewer source files.");
                }
                passages.Add(new TextPassage(line, line + content.Count(c => c == '\n'), content));
            }
            previousEnd = end;
            var next = end;
            if (hasContent && end < text.Length && overlapBytes > 0)
            {
                var overlap = 0;
                while (next > start)
                {
                    var previous = next - 1;
                    if (char.IsLowSurrogate(text[previous]))
                    {
                        previous--;
                    }
                    var rune = Rune.GetRuneAt(text, previous);
                    if (overlap + rune.Utf8SequenceLength > overlapLimit || previous <= start)
                    {
                        break;
                    }
                    overlap += rune.Utf8SequenceLength;
                    next = previous;
                }
            }
            line += text.AsSpan(start, next - start).Count('\n');
            start = next;
        }
        return passages;
    }
}

internal sealed record TextPassage(int StartLine, int EndLine, string Text);
