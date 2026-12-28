// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;
using Foundry.Core.Prompts;
using Spectre.Console;

namespace Foundry.Cli.Prompts;

/// <summary>
/// Production <see cref="IPromptService"/>. Wraps Spectre.Console's
/// prompt APIs so the rest of the CLI never touches the
/// static <see cref="AnsiConsole"/> singleton directly.
/// </summary>
/// <remarks>
/// <para>
/// Use Spectre's asynchronous prompt APIs so the command-owned Ctrl+C handler
/// can cancel an outstanding input read without waiting for another key.
/// </para>
/// <para>
/// Tests can use <see cref="TestPromptService"/> or a scripted Spectre test
/// console instead of an interactive terminal.
/// </para>
/// </remarks>
public sealed class SpectrePromptService : IPromptService
{
    private readonly IAnsiConsole _console;
    private readonly Func<bool> _inputInteractive;

    /// <summary>Production constructor — uses the env-aware factory.</summary>
    public SpectrePromptService() : this(Output.AnsiConsoleFactory.Create())
    {
    }

    /// <summary>DI/test constructor accepting an explicit <see cref="IAnsiConsole"/>.</summary>
    public SpectrePromptService(IAnsiConsole console)
        : this(console, static () => !Console.IsInputRedirected)
    {
    }

    /// <summary>
    /// Test seam: lets unit tests declare whether stdin is an interactive
    /// terminal without redirecting the real console. Production resolves this
    /// from <see cref="Console.IsInputRedirected"/>.
    /// </summary>
    internal SpectrePromptService(IAnsiConsole console, Func<bool> inputInteractive)
    {
        ArgumentNullException.ThrowIfNull(console);
        ArgumentNullException.ThrowIfNull(inputInteractive);
        _console = console;
        _inputInteractive = inputInteractive;
    }

    // Spectre's prompts read keystrokes from stdin. When stdin is redirected
    // (piped input, CI, `echo | foundry ...`), the read hits EOF and Spectre
    // throws — surfacing as an opaque "internal error". Fail fast with an
    // actionable message instead.
    private void RequireInteractiveInput(string message, string hint)
    {
        if (_inputInteractive())
        {
            return;
        }

        throw new FoundryException(ErrorCode.InvalidArgument, message, hint);
    }

    /// <inheritdoc />
    public Task<T> SelectAsync<T>(
        string title,
        IEnumerable<T> choices,
        CancellationToken cancellationToken = default)
        where T : notnull
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(choices);
        cancellationToken.ThrowIfCancellationRequested();
        RequireInteractiveInput(
            "An interactive selection is required, but input is not an interactive terminal.",
            "Re-run in an interactive terminal, or pass the value explicitly as an argument.");

        var prompt = new SelectionPrompt<T>()
            .Title(title)
            .PageSize(10)
            // Type-to-search: as the user types, Spectre shows a search bar
            // and jumps the highlight to the first item whose label contains
            // the query (case-insensitive). Spectre matches against the raw
            // ToString() of each item, NOT the converter output below — so
            // markup styling never participates in the search comparison.
            // Backspace edits the query; arrow keys still navigate.
            .EnableSearch()
            // Choices that implement IPickerLabel supply their own (already
            // escaped) Spectre markup so they can render with color and
            // status glyphs. Everything else falls back to a safe Markup.Escape
            // of ToString() — protects callers from literal '[' crashes.
            .UseConverter(static value => value is IPickerLabel labelled
                ? labelled.ToMarkup()
                : Markup.Escape(value?.ToString() ?? string.Empty));

        // Materialise once — the user might pass a one-shot enumerable.
        prompt.AddChoices(choices);

        return prompt.ShowAsync(_console, cancellationToken);
    }

    /// <inheritdoc />
    public Task<bool> ConfirmAsync(string question, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(question);
        cancellationToken.ThrowIfCancellationRequested();
        RequireInteractiveInput(
            "This action needs confirmation, but input is not an interactive terminal.",
            "Re-run in an interactive terminal, or pass --force to skip the confirmation.");

        // DefaultValue(false): confirmations gate destructive ops, so
        // a thoughtless Enter must not be a "yes".
        var prompt = new ConfirmationPrompt(question)
        {
            DefaultValue = false,
        };

        return prompt.ShowAsync(_console, cancellationToken);
    }

    /// <inheritdoc />
    public Task<string> TextInputAsync(
        string prompt,
        string? placeholder = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(prompt);
        cancellationToken.ThrowIfCancellationRequested();
        RequireInteractiveInput(
            "Text input is required, but input is not an interactive terminal.",
            "Re-run in an interactive terminal, or provide the value as a command argument.");

        var textPrompt = new TextPrompt<string>(prompt)
            .AllowEmpty();

        if (placeholder is not null)
        {
            textPrompt = textPrompt.DefaultValue(placeholder).ShowDefaultValue();
        }

        return textPrompt.ShowAsync(_console, cancellationToken);
    }
}
