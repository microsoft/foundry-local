// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine.Parsing;
using Foundry.Core.Errors;

namespace Foundry.Cli.Errors;

/// <summary>
/// Thrown by <c>Program</c> when the System.CommandLine parser reports one or
/// more errors (unknown option, bad enum value, missing required argument, …).
/// The centralized error handler renders these as a single user-friendly
/// error message (with each parser error on its own line) plus
/// the standard "--help" hint.
/// </summary>
internal sealed class InvalidArgumentsException : FoundryException
{
    /// <summary>The raw parser error messages, in the order the parser produced them.</summary>
    public IReadOnlyList<string> ParserMessages { get; }

    public InvalidArgumentsException(IReadOnlyList<ParseError> errors)
        : base(
            ErrorCode.InvalidArgument,
            BuildMessage(errors),
            hint: "Run 'foundry --help' to see usage.")
    {
        var messages = new string[errors.Count];
        for (var i = 0; i < errors.Count; i++)
        {
            messages[i] = errors[i].Message;
        }
        ParserMessages = messages;
    }

    private static string BuildMessage(IReadOnlyList<ParseError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);

        if (errors.Count == 0)
        {
            // Defensive — caller should never construct with an empty list.
            return "Invalid arguments.";
        }

        return string.Join(Environment.NewLine, errors.Select(e => e.Message));
    }
}
