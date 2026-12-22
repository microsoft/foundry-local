// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Transcribe;

/// <summary>
/// Centralised constants for the transcribe input UX. Mirrors the chat
/// input convention so the prompt bar (Rule + cyan chevron + dim
/// placeholder) is visually identical between the two REPLs. Surfaced as a
/// static helper so unit tests can assert exact wording without booting
/// Spectre.Console.
/// </summary>
internal static class TranscribeInputUx
{
    /// <summary>Placeholder shown when Space-hold is the primary recording control.</summary>
    public const string SpaceHoldPlaceholder = "Press space bar and speak...";

    /// <summary>Placeholder shown when key-up isn't reported and the user must type /record.</summary>
    public const string SlashFallbackPlaceholder = "Type /record to start recording...";

    /// <summary>Placeholder shown when this build only supports file transcription.</summary>
    public const string FileOnlyPlaceholder = "Type /add <path> to transcribe an audio file...";

    /// <summary>Hint shown when no transcript exists yet but microphone recording is available.</summary>
    public const string RecordingOrFileHint =
        "Record something first (Space or /record), or transcribe a file with /add.";

    /// <summary>Hint shown when no transcript exists yet and only file input is available.</summary>
    public const string FileOnlyHint = "Transcribe a file first with /add <path>.";

    /// <summary>Pick the placeholder matching the active reader and mic capability.</summary>
    public static string PlaceholderFor(bool spaceHoldSupported, bool micSupported = true)
    {
        if (!micSupported)
        {
            return FileOnlyPlaceholder;
        }

        return spaceHoldSupported ? SpaceHoldPlaceholder : SlashFallbackPlaceholder;
    }

    public static string EmptyTranscriptHint(bool micSupported) =>
        micSupported ? RecordingOrFileHint : FileOnlyHint;
}
