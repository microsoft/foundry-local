// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Core.Prompts;

/// <summary>
/// Abstraction over interactive console prompts. Every Spectre.Console
/// <c>AnsiConsole.Prompt(...)</c> call site goes through this interface so
/// downstream commands can be unit-tested without driving real TTY input.
/// </summary>
/// <remarks>
/// <para>
/// Two implementations ship:
/// <list type="bullet">
///   <item><c>SpectrePromptService</c> — production. Calls
///     <c>AnsiConsole.Prompt</c> on the configured <c>IAnsiConsole</c>.</item>
///   <item><c>TestPromptService</c> — test double. Returns predetermined values
///     from a queue, throws if the queue underflows.</item>
/// </list>
/// </para>
/// <para>
/// All methods accept a <see cref="CancellationToken"/>. The Spectre
/// implementation observes cancellation between prompts (Spectre's interactive
/// prompts are blocking; mid-prompt cancellation requires terminal input).
/// </para>
/// </remarks>
public interface IPromptService
{
    /// <summary>
    /// Presents <paramref name="choices"/> as a single-select picker titled
    /// <paramref name="title"/> and returns the chosen value.
    /// </summary>
    Task<T> SelectAsync<T>(
        string title,
        IEnumerable<T> choices,
        CancellationToken cancellationToken = default)
        where T : notnull;

    /// <summary>
    /// Asks a yes/no question and returns the user's answer. Implementations
    /// SHOULD default to <c>false</c> on Enter for destructive operations.
    /// </summary>
    Task<bool> ConfirmAsync(
        string question,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a line of free-form text. <paramref name="placeholder"/> may be
    /// rendered as a default value or as ghost-text depending on the implementation.
    /// </summary>
    Task<string> TextInputAsync(
        string prompt,
        string? placeholder = null,
        CancellationToken cancellationToken = default);
}
