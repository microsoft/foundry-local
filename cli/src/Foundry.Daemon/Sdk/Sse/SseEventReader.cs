// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Text;

namespace Foundry.Daemon.Sdk.Sse;

/// <summary>
/// Minimal Server-Sent Events reader. Yields one <see cref="SseEvent"/>
/// per frame (event terminated by a blank line, or by EOF). Comment
/// lines (<c>:</c> prefix), unknown field names, and trailing CR are
/// handled per the WHATWG EventSource specification.
/// </summary>
internal static class SseEventReader
{
    public static async IAsyncEnumerable<SseEvent> ReadAsync(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);

        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

        string? eventType = null;
        StringBuilder? data = null;

        while (true)
        {
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (line.Length == 0)
            {
                // Blank line terminates the current event. Per spec we only
                // dispatch when the data buffer is non-null (i.e. at least
                // one `data:` field was seen); a lone `event:` with no data
                // is dropped.
                if (data is not null)
                {
                    yield return new SseEvent(eventType ?? string.Empty, data.ToString());
                }
                eventType = null;
                data = null;
                continue;
            }

            if (line[0] == ':')
            {
                // Comment line. Ignore.
                continue;
            }

            var colon = line.IndexOf(':');
            string field;
            string value;
            if (colon < 0)
            {
                field = line;
                value = string.Empty;
            }
            else
            {
                field = line[..colon];
                var start = colon + 1;
                if (start < line.Length && line[start] == ' ')
                {
                    start++;
                }
                value = line[start..];
            }

            switch (field)
            {
                case "event":
                    eventType = value;
                    break;
                case "data":
                    data ??= new StringBuilder();
                    if (data.Length > 0)
                    {
                        data.Append('\n');
                    }
                    data.Append(value);
                    break;
                default:
                    // Unknown field names (id, retry, etc.) are ignored.
                    break;
            }
        }

        if (data is not null)
        {
            yield return new SseEvent(eventType ?? string.Empty, data.ToString());
        }
    }
}
