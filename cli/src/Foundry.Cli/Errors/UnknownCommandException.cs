// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;

namespace Foundry.Cli.Errors;

/// <summary>
/// Thrown by the parser-handling code in <c>Program</c> when the user supplies
/// an unknown top-level command. Carries the attempted command and an optional
/// fuzzy-matched suggestion so the centralized error handler can render the
/// canonical "Unknown command / Did you mean / --help" output.
/// </summary>
/// <remarks>
/// Exit code 2. <c>UnknownCommand</c> is a distinct <see cref="ErrorCode"/>
/// (not <see cref="ErrorCode.InvalidArgument"/>) so JSON consumers can
/// distinguish "you typed a command we don't have" from "you passed a flag with
/// the wrong value", even though they share an exit code.
/// </remarks>
internal sealed class UnknownCommandException : FoundryException
{
    /// <summary>The unrecognized token the user typed.</summary>
    public string Attempted { get; }

    /// <summary>Closest known command (Levenshtein), or <c>null</c> if no candidate is close enough.</summary>
    public string? Suggestion { get; }

    public UnknownCommandException(string attempted, string? suggestion)
        : base(
            ErrorCode.UnknownCommand,
            $"Unknown command: '{attempted}'",
            hint: BuildHint(suggestion))
    {
        Attempted = attempted;
        Suggestion = suggestion;
    }

    private static string BuildHint(string? suggestion) =>
        suggestion is null
            ? "Run 'foundry --help' to see available commands."
            : $"Did you mean '{suggestion}'? Run 'foundry --help' to see available commands.";
}
