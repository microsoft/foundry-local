// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Transcribe.Slash;

/// <summary>
/// Parses and dispatches slash-prefixed input lines for the transcribe REPL.
/// Owns the command registry — every <see cref="ITranscribeSlashCommand"/>
/// registered here is available both to <c>/help</c> (for listing) and to
/// the input loop (for dispatch).
/// </summary>
/// <remarks>
/// Mirrors <see cref="Foundry.Cli.Commands.Chat.Slash.SlashCommandRouter"/>
/// — the parsing logic is identical, the only difference is the bound
/// command interface (<see cref="ITranscribeSlashCommand"/> instead of
/// <see cref="Foundry.Cli.Commands.Chat.Slash.IChatSlashCommand"/>). A
/// single generic router would have required cascading the type parameter
/// through every chat call site; the parallel type keeps the surgical
/// scope of the transcribe addition local.
/// </remarks>
public sealed class TranscribeSlashCommandRouter
{
    private readonly Dictionary<string, ITranscribeSlashCommand> _commands =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly List<ITranscribeSlashCommand> _ordered = new();

    /// <summary>Every registered command in registration order.</summary>
    public IReadOnlyList<ITranscribeSlashCommand> Commands => _ordered;

    /// <summary>Adds <paramref name="command"/> and all of its aliases to the registry.</summary>
    public TranscribeSlashCommandRouter Register(ITranscribeSlashCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        AddKey(command.Name, command);
        foreach (var alias in command.Aliases)
        {
            AddKey(alias, command);
        }
        _ordered.Add(command);
        return this;
    }

    /// <summary>True when <paramref name="line"/> looks like a slash command.</summary>
    public static bool IsSlashCommand(string? line) =>
        line is not null && line.Length > 0 && line[0] == '/';

    /// <summary>
    /// Dispatches <paramref name="line"/>. Behaviour matches the chat router:
    /// strip leading slash, split on the first whitespace, look up case-insensitively.
    /// Unknown / empty commands render a friendly error and return
    /// <see cref="TranscribeSlashResult.Continue"/>.
    /// </summary>
    public async Task<TranscribeSlashResult> DispatchAsync(
        string line,
        TranscribeSessionContext context,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(line);
        ArgumentNullException.ThrowIfNull(context);

        if (!IsSlashCommand(line))
        {
            throw new ArgumentException("Line is not a slash command.", nameof(line));
        }

        var trimmed = line[1..].TrimStart();
        if (trimmed.Length == 0)
        {
            context.StatusRenderer.RenderError(new Foundry.Core.Errors.FoundryException(
                Foundry.Core.Errors.ErrorCode.InvalidArgument,
                "Empty slash command.",
                hint: "Type /help to list available commands."));
            return TranscribeSlashResult.Continue;
        }

        var spaceIndex = trimmed.IndexOf(' ');
        var name = spaceIndex < 0 ? trimmed : trimmed[..spaceIndex];
        var argument = spaceIndex < 0 ? string.Empty : trimmed[(spaceIndex + 1)..].TrimStart();

        if (!_commands.TryGetValue(name, out var command))
        {
            context.StatusRenderer.RenderError(new Foundry.Core.Errors.FoundryException(
                Foundry.Core.Errors.ErrorCode.InvalidArgument,
                $"Unknown slash command '/{name}'.",
                hint: "Type /help to list available commands."));
            return TranscribeSlashResult.Continue;
        }

        return await command.ExecuteAsync(context, argument, cancellationToken).ConfigureAwait(false);
    }

    private void AddKey(string key, ITranscribeSlashCommand command)
    {
        if (_commands.TryGetValue(key, out var existing))
        {
            throw new ArgumentException(
                $"Slash command '/{key}' is already registered to {existing.GetType().Name}.",
                nameof(command));
        }
        _commands[key] = command;
    }
}
