// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Platform;

/// <summary>
/// Minimal CSV parser for fixed PowerShell <c>ConvertTo-Csv -NoTypeInformation</c> output.
/// Handles the standard cases: comma separator, optional double-quote wrapping with
/// <c>""</c> escape. Carriage returns are tolerated (Windows line endings); the parser
/// does not allow embedded newlines in fields, which matches the WMI fields we read.
/// </summary>
internal static class CsvParser
{
    public static IReadOnlyList<IReadOnlyList<string>> Parse(string csv)
    {
        if (string.IsNullOrWhiteSpace(csv))
        {
            return Array.Empty<IReadOnlyList<string>>();
        }

        var rows = new List<IReadOnlyList<string>>();
        foreach (var rawLine in csv.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0) continue;
            rows.Add(ParseLine(line));
        }
        return rows;
    }

    /// <summary>Splits one CSV record into its raw field values.</summary>
    private static List<string> ParseLine(string line)
    {
        var fields = new List<string>();
        var i = 0;
        while (i <= line.Length)
        {
            if (i == line.Length)
            {
                fields.Add(string.Empty);
                break;
            }

            if (line[i] == '"')
            {
                // Quoted field — read until the matching quote, allowing "" as escape.
                var sb = new System.Text.StringBuilder();
                i++; // consume opening quote
                while (i < line.Length)
                {
                    if (line[i] == '"')
                    {
                        if (i + 1 < line.Length && line[i + 1] == '"')
                        {
                            sb.Append('"');
                            i += 2;
                        }
                        else
                        {
                            i++; // consume closing quote
                            break;
                        }
                    }
                    else
                    {
                        sb.Append(line[i]);
                        i++;
                    }
                }
                fields.Add(sb.ToString());

                // Skip trailing comma if present.
                if (i < line.Length && line[i] == ',') i++;
                else if (i >= line.Length) break;
            }
            else
            {
                var commaIdx = line.IndexOf(',', i);
                if (commaIdx < 0)
                {
                    fields.Add(line[i..]);
                    break;
                }
                fields.Add(line[i..commaIdx]);
                i = commaIdx + 1;
            }
        }
        return fields;
    }
}
