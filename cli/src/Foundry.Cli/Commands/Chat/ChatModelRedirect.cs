// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Chat;

/// <summary>
/// Rejects known non-chat model types before download or load and points users
/// to the matching command.
/// </summary>
internal static class ChatModelRedirect
{
    /// <summary>
    /// Throws if <paramref name="model"/> is a speech-recognition model.
    /// Called BEFORE any download path so the user doesn't pay for a 1.5 GB
    /// pull only to hit the wrong-tool error at load time.
    /// </summary>
    public static void GuardChatTarget(ModelDetail model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var (kind, command) = model.Type switch
        {
            ModelType.Speech => ("speech", $"foundry transcribe --model {model.Alias} <file>"),
            ModelType.Ranking => ("ranking", $"foundry rank {model.Alias} --help"),
            ModelType.Decision => ("decision", $"foundry decide {model.Alias} --help"),
            _ => (null, null),
        };
        if (kind is null)
        {
            return;
        }

        throw new FoundryException(
            ErrorCode.InvalidArgument,
            $"'{model.Alias}' is a {kind} model and can't be used for chat or text completion.",
            hint: $"Try '{command}' instead.");
    }
}
