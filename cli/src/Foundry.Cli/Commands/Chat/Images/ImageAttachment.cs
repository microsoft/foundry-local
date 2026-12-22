// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Chat.Images;

/// <summary>
/// A validated local-file image attachment queued for the next user turn on
/// a multimodal model. Carries the raw file bytes; base64 encoding is the
/// wire layer's responsibility.
/// </summary>
/// <remarks>
/// <see cref="Bytes"/> is held as a mutable array for AOT-friendly allocation;
/// callers must not mutate it.
/// </remarks>
public sealed record ImageAttachment(
    string Path,
    string FileName,
    string MimeType,
    int WidthPx,
    int HeightPx,
    byte[] Bytes);
