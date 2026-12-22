// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Chat.Images;

/// <summary>
/// Rejects image attachments aimed at a model that doesn't support image
/// input. Counterpart to <see cref="ChatModelRedirect"/> for chat/complete
/// commands; centralised so the wording matches across <c>/image</c>,
/// <c>--image</c>, and the chat-loop routing.
/// </summary>
internal static class MultimodalAttachmentGuard
{
    public static void RequireMultimodalModel(ModelDetail model)
    {
        ArgumentNullException.ThrowIfNull(model);
        if (model.Type == ModelType.Multimodal)
        {
            return;
        }

        throw new FoundryException(
            ErrorCode.InvalidArgument,
            $"'{model.Alias}' is not a multimodal model and can't accept image input.",
            hint: "Use a multimodal model (e.g. `foundry model list --type multimodal`) to chat with images.");
    }
}
