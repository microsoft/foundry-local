// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Chat.Images;

/// <summary>
/// Translates raw <c>--image</c> CLI argument paths into validated
/// <see cref="ImageAttachment"/> instances. Centralised so the
/// <c>chat</c> and <c>complete</c> commands share one validation entry
/// point and one error wording.
/// </summary>
internal static class ImageOptionParser
{
    public static IReadOnlyList<ImageAttachment> ResolveAndValidate(
        IReadOnlyList<string> rawPaths,
        ModelDetail model,
        IImageFileSystem? fileSystem = null)
    {
        ArgumentNullException.ThrowIfNull(rawPaths);
        ArgumentNullException.ThrowIfNull(model);

        if (rawPaths.Count == 0)
        {
            return Array.Empty<ImageAttachment>();
        }

        MultimodalAttachmentGuard.RequireMultimodalModel(model);

        var attachments = new List<ImageAttachment>(rawPaths.Count);
        foreach (var path in rawPaths)
        {
            attachments.Add(ImageAttachmentValidator.Validate(path, fileSystem));
        }

        ImageAttachmentValidator.ValidateRequestLimits(attachments);
        return attachments;
    }
}
