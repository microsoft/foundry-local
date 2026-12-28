// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat.Images;
using Foundry.Core.Errors;

namespace Foundry.Cli.Commands.Chat.Slash;

/// <summary>
/// <c>/image &lt;path&gt;</c> — validates a local-file image and queues it to
/// be sent with the next user turn. Queue is drained on successful submission
/// and reset by <c>/clear</c>; preserved on per-turn cancellation so retry
/// doesn't require re-typing the path.
/// </summary>
internal sealed class ImageSlashCommand : IChatSlashCommand
{
    private readonly IImageFileSystem _fileSystem;

    public ImageSlashCommand()
        : this(DefaultImageFileSystem.Instance)
    {
    }

    public ImageSlashCommand(IImageFileSystem fileSystem)
    {
        ArgumentNullException.ThrowIfNull(fileSystem);
        _fileSystem = fileSystem;
    }

    public string Name => "image";
    public string Usage => "/image <path>";
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "Attach a local image (PNG, JPEG, WEBP) to the next user turn.";

    public Task<SlashResult> ExecuteAsync(
        ChatSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(argument))
        {
            context.Renderer.RenderError(new FoundryException(
                ErrorCode.InvalidArgument,
                "Usage: /image <path>",
                hint: "Pass a path to a PNG, JPEG, or WEBP file."));
            return Task.FromResult(SlashResult.Continue);
        }

        ImageAttachment attachment;
        try
        {
            attachment = ImageAttachmentValidator.Validate(argument, _fileSystem);
        }
        catch (FoundryException ex)
        {
            context.Renderer.RenderError(ex);
            return Task.FromResult(SlashResult.Continue);
        }

        var projected = new List<ImageAttachment>(context.PendingImages.Count + 1);
        projected.AddRange(context.PendingImages);
        projected.Add(attachment);

        try
        {
            ImageAttachmentValidator.ValidateRequestLimits(projected);
        }
        catch (FoundryException ex)
        {
            context.Renderer.RenderError(ex);
            return Task.FromResult(SlashResult.Continue);
        }

        context.PendingImages.Add(attachment);
        var pending = context.PendingImages.Count;
        context.Renderer.RenderSuccess(
            $"📎 Attached {attachment.FileName} ({FormatSize(attachment.Bytes.LongLength)}) — {pending} pending");
        return Task.FromResult(SlashResult.Continue);
    }

    internal static string FormatSize(long bytes)
    {
        if (bytes >= 1024L * 1024L)
        {
            return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{bytes / (double)(1024 * 1024):0.0} MB");
        }

        if (bytes >= 1024L)
        {
            return string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"{bytes / 1024d:0.#} KB");
        }

        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{bytes} B");
    }
}
