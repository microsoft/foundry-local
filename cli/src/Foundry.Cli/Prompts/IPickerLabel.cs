// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Prompts;

/// <summary>
/// Opt-in interface that lets a picker choice supply its own Spectre.Console
/// markup string (colors, status glyphs). When a choice implements this,
/// <see cref="SpectrePromptService.SelectAsync{T}"/> uses <see cref="ToMarkup"/>
/// verbatim instead of escaping <see cref="object.ToString"/>.
/// </summary>
/// <remarks>
/// <para>
/// The contract is: implementers are responsible for escaping any user-supplied
/// substrings via <c>Spectre.Console.Markup.Escape</c>. Returning unescaped
/// arbitrary input will crash Spectre on a literal '['.
/// </para>
/// <para>
/// The interface lives in <c>Foundry.Cli.Prompts</c> rather than in
/// <c>Foundry.Core.Prompts</c> because Spectre markup is a renderer-specific
/// concern; <see cref="Foundry.Core.Prompts.IPromptService"/> stays
/// renderer-neutral.
/// </para>
/// </remarks>
internal interface IPickerLabel
{
    /// <summary>Spectre.Console markup for this choice. Implementers MUST escape user-supplied substrings.</summary>
    string ToMarkup();
}
