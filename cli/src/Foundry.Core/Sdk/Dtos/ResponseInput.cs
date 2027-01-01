// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Sdk.Dtos;

/// <summary>
/// Discriminator for content items in a Responses-API input turn. Today
/// only text and base64-encoded images are carried over the wire;
/// future modalities (audio, video) can extend this enum without a
/// protocol break.
/// </summary>
public enum ResponseInputItemKind
{
    Text = 0,
    ImageBase64,
}

/// <summary>
/// Single content item inside a <see cref="ResponseInputTurn"/>. Exactly
/// one payload shape is populated per item, matching
/// <see cref="Kind"/>.
/// </summary>
public sealed class ResponseInputItem
{
    /// <summary>Discriminator for the populated payload field(s).</summary>
    public required ResponseInputItemKind Kind { get; init; }

    /// <summary>Populated when <see cref="Kind"/> is <see cref="ResponseInputItemKind.Text"/>.</summary>
    public string? Text { get; init; }

    /// <summary>Populated when <see cref="Kind"/> is <see cref="ResponseInputItemKind.ImageBase64"/>.</summary>
    public string? ImageMimeType { get; init; }

    /// <summary>Populated when <see cref="Kind"/> is <see cref="ResponseInputItemKind.ImageBase64"/>.</summary>
    public string? ImageBase64 { get; init; }
}

/// <summary>
/// One turn of input to the Responses API — a role plus an ordered list
/// of content items (mixed text and image items are allowed on user
/// turns).
/// </summary>
public sealed class ResponseInputTurn
{
    public required ChatRole Role { get; init; }
    public required IReadOnlyList<ResponseInputItem> Items { get; init; }
}
