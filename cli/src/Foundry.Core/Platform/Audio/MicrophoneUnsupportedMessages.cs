// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;

namespace Foundry.Core.Platform.Audio;

/// <summary>
/// Which follow-up hint to attach when surfacing an "unsupported microphone"
/// error to the user. Centralising the hint catalog keeps the wording uniform
/// across the chat voice path, the transcribe REPL, and the
/// <see cref="UnsupportedMicrophoneCapture"/> fallback so the user-visible
/// experience cannot drift between call sites.
/// </summary>
public enum MicrophoneUnsupportedHint
{
    /// <summary>Suggest using <c>/add &lt;path&gt;</c> to transcribe a file instead.</summary>
    AddFile,

    /// <summary>Suggest disabling voice mode with <c>/voice off</c>.</summary>
    VoiceOff,
}

/// <summary>
/// Builds the user-visible <see cref="FoundryException"/> for every
/// "microphone unsupported in this build" path. All wording is platform-neutral
/// — the message never names Windows, macOS, or Linux so the user sees the
/// same text regardless of which OS the binary was published for.
/// </summary>
public static class MicrophoneUnsupportedMessages
{
    /// <summary>The single user-visible "unsupported" message body.</summary>
    public const string Message =
        "Live microphone recording isn't available in this build.";

    /// <summary>Hint suggesting the <c>/add &lt;path&gt;</c> file fallback.</summary>
    public const string AddFileHint =
        "Use '/add <path>' inside the transcribe session to transcribe an audio file instead.";

    /// <summary>Hint suggesting <c>/voice off</c> to return to typing.</summary>
    public const string VoiceOffHint =
        "Use '/voice off' to return to normal typing, or run 'foundry transcribe' and use '/add <path>' there to transcribe an audio file.";

    /// <summary>Builds the typed exception, with the platform-neutral message + selected hint.</summary>
    public static FoundryException CreateException(MicrophoneUnsupportedHint hint) =>
        new(ErrorCode.InvalidArgument, Message, hint: HintFor(hint));

    private static string HintFor(MicrophoneUnsupportedHint hint) => hint switch
    {
        MicrophoneUnsupportedHint.AddFile => AddFileHint,
        MicrophoneUnsupportedHint.VoiceOff => VoiceOffHint,
        _ => AddFileHint,
    };
}
