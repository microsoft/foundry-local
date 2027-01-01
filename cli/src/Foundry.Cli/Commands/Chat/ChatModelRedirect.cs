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
    /// Throws if <paramref name="model"/> is known to be incompatible with chat or text completion.
    /// </summary>
    public static void GuardChatTarget(ModelDetail model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var (kind, command) = model.Type switch
        {
            ModelType.Speech => ("a speech model", $"foundry transcribe --model {model.Alias} <file>"),
            ModelType.Embedding => ("an embedding model", $"foundry embed {model.Alias} --help"),
            ModelType.Ranking => ("a ranking model", $"foundry rank {model.Alias} --help"),
            ModelType.Decision => ("a decision model", $"foundry decide {model.Alias} --help"),
            _ => (null, null),
        };
        if (kind is null)
        {
            return;
        }

        throw new FoundryException(
            ErrorCode.InvalidArgument,
            $"'{model.Alias}' is {kind} and can't be used for chat or text completion.",
            hint: $"Try '{command}' instead.");
    }
}
