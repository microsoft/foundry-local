// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Transcribe;

/// <summary>
/// Inverse of <see cref="Foundry.Cli.Commands.Chat.ChatModelRedirect"/>:
/// rejects non-speech models early in the <c>foundry transcribe</c> flow with
/// a typed <see cref="FoundryException"/> that points the user back at
/// <c>chat</c> / <c>complete</c>. Centralised so the message and exit code
/// stay in sync with the chat-side guard.
/// </summary>
internal static class NonSpeechModelGuard
{
    /// <summary>
    /// Throws if <paramref name="model"/> is not a speech-recognition model.
    /// Called BEFORE the download/load path so the user doesn't pay for a
    /// gigabytes-large pull only to hit the wrong-tool error at session
    /// open time.
    /// </summary>
    public static void GuardTranscribeTarget(ModelDetail model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (model.Type == ModelType.Speech)
        {
            return;
        }

        throw new FoundryException(
            ErrorCode.InvalidArgument,
            $"'{model.Alias}' is not a speech model and can't be used for transcription.",
            hint: $"Use 'foundry chat --model {model.Alias}' or 'foundry complete' instead.");
    }
}
