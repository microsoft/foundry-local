// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Chat.Slash;

/// <summary>
/// Parses and dispatches slash-prefixed input lines. Owns the command
/// registry — every <see cref="IChatSlashCommand"/> registered here is
/// available both to <c>/help</c> (for listing) and to the chat input loop
/// (for dispatch).
/// </summary>
public sealed class SlashCommandRouter
{
    // Case-insensitive lookup: users routinely type "/Help" or "/EXIT" by
    // accident. Aliases share the same dictionary so /? and /help both hit
    // the same handler.
    private readonly Dictionary<string, IChatSlashCommand> _commands =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly List<IChatSlashCommand> _ordered = new();

    /// <summary>Every registered command in registration order.</summary>
    public IReadOnlyList<IChatSlashCommand> Commands => _ordered;

    /// <summary>Adds <paramref name="command"/> and all of its aliases to the registry.</summary>
    public SlashCommandRouter Register(IChatSlashCommand command)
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

    /// <summary>
    /// Returns <c>true</c> when <paramref name="line"/> looks like a slash
    /// command (starts with <c>/</c>). Tests can use this to assert routing
    /// without invoking the dispatcher.
    /// </summary>
    public static bool IsSlashCommand(string? line) =>
        line is not null && line.Length > 0 && line[0] == '/';

    /// <summary>
    /// Dispatches <paramref name="line"/>. The leading slash is stripped, the
    /// first whitespace-delimited token is the command name; the remainder
    /// (if any) is passed verbatim as the argument. Unknown commands render
    /// a friendly error and return <see cref="SlashResult.Continue"/>.
    /// </summary>
    public async Task<SlashResult> DispatchAsync(
        string line,
        ChatSessionContext context,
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
            context.Renderer.RenderError(new Foundry.Core.Errors.FoundryException(
                Foundry.Core.Errors.ErrorCode.InvalidArgument,
                "Empty slash command.",
                hint: "Type /help to list available commands."));
            return SlashResult.Continue;
        }

        // Split once on whitespace so multi-word arguments (e.g.
        // "/system You are a Python expert.") survive intact.
        var spaceIndex = trimmed.IndexOf(' ');
        var name = spaceIndex < 0 ? trimmed : trimmed[..spaceIndex];
        var argument = spaceIndex < 0 ? string.Empty : trimmed[(spaceIndex + 1)..].TrimStart();

        if (!_commands.TryGetValue(name, out var command))
        {
            context.Renderer.RenderError(new Foundry.Core.Errors.FoundryException(
                Foundry.Core.Errors.ErrorCode.InvalidArgument,
                $"Unknown slash command '/{name}'.",
                hint: "Type /help to list available commands."));
            return SlashResult.Continue;
        }

        return await command.ExecuteAsync(context, argument, cancellationToken).ConfigureAwait(false);
    }

    private void AddKey(string key, IChatSlashCommand command)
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
