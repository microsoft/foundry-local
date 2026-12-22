// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Spectre.Console;

namespace Foundry.Cli.Output;

/// <summary>
/// Internal extensions over Spectre.Console <see cref="Color"/> shared by
/// every renderer / input reader in <c>Foundry.Cli</c>. Lives next to the
/// renderer because the colour palette itself is owned there.
/// </summary>
internal static class SpectreColorExtensions
{
    /// <summary>
    /// Returns the <c>rgb(R,G,B)</c> Spectre markup token for
    /// <paramref name="color"/>. Centralised so the chat surfaces and the
    /// shared <see cref="TextRenderer"/> agree on the encoding.
    /// </summary>
    public static string ToMarkup(this Color color) =>
        $"rgb({color.R},{color.G},{color.B})";
}
