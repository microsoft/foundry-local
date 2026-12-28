// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text;
using System.Text.Json;
using Foundry.Core.Errors;

namespace Foundry.Cli.Commands.Embed;

/// <summary>Bounded JSONL reads: limits apply to encoded UTF-16 characters, before JSON decoding.</summary>
internal static class EmbedJsonlInput
{
    internal const int MaxDocumentChars = 4_194_304;
    internal const int MaxRecordChars = 1_048_576;
    internal const int MaxRecords = 4096;

    internal static async Task<IReadOnlyList<string>> ReadAsync(
        TextReader reader, CancellationToken cancellationToken = default)
    {
        var input = new List<string>();
        var line = new StringBuilder();
        var buffer = new char[4096];
        var total = 0;
        var lineNumber = 1;
        var previousCr = false;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }
            total += read;
            if (total > MaxDocumentChars)
            {
                throw Limit($"JSONL document exceeds the {MaxDocumentChars} character limit.");
            }
            for (var i = 0; i < read; i++)
            {
                var ch = buffer[i];
                if (ch == '\n' && previousCr)
                {
                    previousCr = false;
                    continue;
                }
                if (ch is '\r' or '\n')
                {
                    AddRecord(input, line, lineNumber++);
                    line.Clear();
                }
                else
                {
                    if (line.Length == MaxRecordChars)
                    {
                        throw Limit($"JSONL record {lineNumber} exceeds the {MaxRecordChars} character limit.");
                    }
                    line.Append(ch);
                }
                previousCr = ch == '\r';
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        AddRecord(input, line, lineNumber);
        if (input.Count == 0)
        {
            throw new FoundryException(ErrorCode.InvalidArgument, "JSONL input requires at least one non-blank JSON string record.");
        }
        return input;
    }

    private static void AddRecord(List<string> input, StringBuilder line, int lineNumber)
    {
        var record = line.ToString();
        if (string.IsNullOrWhiteSpace(record))
        {
            return;
        }
        if (input.Count == MaxRecords)
        {
            throw Limit($"JSONL input exceeds the {MaxRecords} record limit.");
        }
        string? text;
        try
        {
            text = JsonSerializer.Deserialize(record, EmbedCommandJsonContext.Default.String);
        }
        catch (JsonException)
        {
            throw new FoundryException(ErrorCode.InvalidArgument,
                $"JSONL record {lineNumber} must contain exactly one valid JSON string.");
        }
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new FoundryException(ErrorCode.InvalidArgument,
                $"JSONL record {lineNumber} must contain a non-blank JSON string.");
        }
        input.Add(text);
    }

    private static FoundryException Limit(string message) => new(ErrorCode.InvalidArgument, message);
}
