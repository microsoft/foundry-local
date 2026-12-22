// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Chat;

/// <summary>
/// In-memory record of a single <c>foundry chat</c> session — the message
/// list plus the optional system prompt. Pure POCO so the chat loop and the
/// slash commands can mutate it without going through the renderer.
/// </summary>
/// <remarks>
/// The system prompt, when present, is stored separately and prepended to
/// the wire-format message list returned by <see cref="BuildWireMessages"/>.
/// This keeps <c>/system</c> idempotent — replacing the prompt doesn't have
/// to walk the user-turn history looking for an old <see cref="ChatRole.System"/>
/// entry to evict.
/// </remarks>
public sealed class ChatConversation
{
    private readonly List<ChatTurn> _turns = new();

    /// <summary>Optional system prompt; <c>null</c> when not set.</summary>
    public string? SystemPrompt { get; private set; }

    /// <summary>Read-only view over the recorded turns (user + assistant).</summary>
    public IReadOnlyList<ChatTurn> Turns => _turns;

    /// <summary>Records a turn and returns it for fluent chaining.</summary>
    public ChatTurn AddTurn(
        ChatRole role,
        string content,
        IReadOnlyList<ChatTurnAttachment>? attachments = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        var turn = new ChatTurn(
            role,
            content,
            DateTimeOffset.UtcNow,
            attachments ?? Array.Empty<ChatTurnAttachment>());
        _turns.Add(turn);
        return turn;
    }

    /// <summary>Removes a previously recorded turn.</summary>
    public bool RemoveTurn(ChatTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        return _turns.Remove(turn);
    }

    /// <summary>Clears every recorded turn. The system prompt is preserved.</summary>
    public void Clear() => _turns.Clear();

    /// <summary>
    /// Sets or replaces the system prompt. Pass <c>null</c> or whitespace to
    /// clear it.
    /// </summary>
    public void SetSystemPrompt(string? prompt) =>
        SystemPrompt = string.IsNullOrWhiteSpace(prompt) ? null : prompt;

    /// <summary>
    /// Builds the wire-format <see cref="ChatMessage"/> sequence forwarded to
    /// the daemon — system prompt first (when present), then every recorded
    /// turn in order.
    /// </summary>
    public IReadOnlyList<ChatMessage> BuildWireMessages()
    {
        var messages = new List<ChatMessage>(_turns.Count + 1);
        if (SystemPrompt is not null)
        {
            messages.Add(new ChatMessage { Role = ChatRole.System, Content = SystemPrompt });
        }

        foreach (var turn in _turns)
        {
            messages.Add(new ChatMessage { Role = turn.Role, Content = turn.Content });
        }

        return messages;
    }
}

/// <summary>
/// One recorded turn in a <see cref="ChatConversation"/>. Captures the
/// timestamp so <c>/history</c> and <c>/context</c> can render an audit trail
/// without re-deriving it from the user's clock.
/// </summary>
public sealed record ChatTurn(
    ChatRole Role,
    string Content,
    DateTimeOffset Timestamp,
    IReadOnlyList<ChatTurnAttachment> Attachments)
{
    /// <summary>Back-compat ctor for tests / callers without attachments.</summary>
    public ChatTurn(ChatRole role, string content, DateTimeOffset timestamp)
        : this(role, content, timestamp, Array.Empty<ChatTurnAttachment>())
    {
    }
}

/// <summary>
/// Lightweight display-only metadata for an image attached to a <see cref="ChatTurn"/>.
/// Kept separate from <c>ImageAttachment</c> so the conversation history doesn't
/// retain raw image bytes for the lifetime of the session.
/// </summary>
public sealed record ChatTurnAttachment(string FileName, string MimeType, int WidthPx, int HeightPx);
