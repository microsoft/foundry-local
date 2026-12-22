// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat.Images;
using Foundry.Cli.Commands.Chat.Input;
using Foundry.Cli.Commands.Chat.Slash;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Spectre.Console;

namespace Foundry.Cli.Commands.Chat;

/// <summary>
/// One iteration of the chat REPL: read a line of input → if it's a slash
/// command, dispatch; otherwise generate a completion and record the final
/// assistant message.
/// </summary>
/// <remarks>
/// Pure orchestration — the actual side effects live behind
/// <see cref="IChatInputReader"/>, <see cref="IChatSession"/>, and
/// <see cref="Markdown.IChatMarkdownRenderer"/>. Tests substitute the
/// reader and session and assert the conversation state after one or more
/// iterations.
/// </remarks>
public sealed class ChatLoop
{
    private readonly IChatInputReader _input;
    private readonly IChatSession _session;
    private readonly ChatSessionContext _context;
    private readonly bool _stream;
    private readonly IAnsiConsole _streamConsole;
    private readonly Func<CancellationTokenSource, IDisposable> _registerPerTurnCancellation;
    private readonly IChatVoiceInputSession? _voice;
    private readonly IResponsesService? _responsesService;
    private readonly TimeProvider _timeProvider;
    private IResponsesSession? _responsesSession;
    private bool _seedNativeSession = true;
    private int _synchronizedTurnCount;

    public ChatLoop(
        IChatInputReader input,
        IChatSession session,
        ChatSessionContext context,
        IAnsiConsole streamConsole,
        bool stream = true,
        Func<CancellationTokenSource, IDisposable>? registerPerTurnCancellation = null,
        IChatVoiceInputSession? voice = null,
        IResponsesService? responsesService = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(streamConsole);
        _input = input;
        _session = session;
        _context = context;
        _streamConsole = streamConsole;
        _stream = stream;
        _registerPerTurnCancellation = registerPerTurnCancellation ?? RegisterConsoleCancelHandler;
        _voice = voice;
        _responsesService = responsesService;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _context.SetNativeSessionReset(ResetNativeSessionAsync);
    }

    /// <summary>
    /// Runs the REPL until the user types <c>/exit</c>, sends EOF, or the
    /// supplied <paramref name="cancellationToken"/> fires. Returns the
    /// number of completed iterations — useful for tests and telemetry.
    /// </summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken)
    {
        var iterations = 0;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = _voice is { Enabled: true }
                        ? await _voice.ReadInputAsync(cancellationToken).ConfigureAwait(false)
                        : await _input.ReadAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Foundry.Core.Errors.FoundryException ex) when (_voice is { Enabled: true })
                {
                    _context.Renderer.RenderError(ex);
                    _voice.Disable();
                    _context.Renderer.RenderInfo("Voice mode disabled. Returning to typed input.");
                    continue;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                if (line is null)
                {
                    // EOF or Ctrl+Z — leave cleanly.
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (SlashCommandRouter.IsSlashCommand(line))
                {
                    var result = await _context.SlashCommands.DispatchAsync(line, _context, cancellationToken).ConfigureAwait(false);
                    if (result.Kind == SlashResultKind.Exit)
                    {
                        break;
                    }

                    if (result.Kind == SlashResultKind.SubmitPrompt)
                    {
                        if (!string.IsNullOrWhiteSpace(result.Prompt))
                        {
                            await ProcessUserTurnAsync(result.Prompt, cancellationToken).ConfigureAwait(false);
                        }

                        iterations++;
                        continue;
                    }

                    iterations++;
                    continue;
                }

                await ProcessUserTurnAsync(line, cancellationToken).ConfigureAwait(false);
                iterations++;
            }

            return iterations;
        }
        finally
        {
            if (_responsesSession is not null)
            {
                await _responsesSession.DisposeAsync().ConfigureAwait(false);
                _responsesSession = null;
            }
        }
    }

    private async Task ProcessUserTurnAsync(string userInput, CancellationToken cancellationToken)
    {
        var hasPendingImages = _context.PendingImages.Count > 0;

        if (hasPendingImages || _context.UseResponsesTransport)
        {
            await ProcessResponsesTurnAsync(userInput, cancellationToken).ConfigureAwait(false);
            return;
        }

        await ProcessChatTurnAsync(userInput, cancellationToken).ConfigureAwait(false);
    }

    private async Task ProcessChatTurnAsync(string userInput, CancellationToken cancellationToken)
    {
        var userTurn = _context.Conversation.AddTurn(ChatRole.User, userInput);
        var messages = BuildSessionInput(_seedNativeSession);
        _seedNativeSession = false;

        using var perTurnCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var perTurnCancellation = _registerPerTurnCancellation(perTurnCts);
        GenerationResult result;

        try
        {
            try
            {
                var collector = new GenerationStreamCollector(_timeProvider);
                result = await collector.CollectChatAsync(
                    _session.StreamCompletionAsync(messages, _context.Options, perTurnCts.Token),
                    _stream ? value => _streamConsole.Write(value) : null,
                    perTurnCts.Token).ConfigureAwait(false);
            }
            finally
            {
                if (_stream)
                {
                    _streamConsole.WriteLine();
                }
            }
        }
        catch (OperationCanceledException) when (perTurnCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _context.Conversation.RemoveTurn(userTurn);
            await ResetNativeSessionAsync(CancellationToken.None).ConfigureAwait(false);
            _context.Renderer.RenderInfo("Response cancelled.");
            return;
        }
        catch (Foundry.Core.Errors.FoundryException ex)
        {
            _context.Conversation.RemoveTurn(userTurn);
            await ResetNativeSessionAsync(CancellationToken.None).ConfigureAwait(false);
            _context.Renderer.RenderError(ex);
            return;
        }

        _context.RecordSuccessfulResult(result);
        var fullResponse = result.Text;

        if (!_stream)
        {
            try
            {
                _context.MarkdownRenderer.Render(fullResponse);
            }
            catch (Exception ex)
            {
                _context.Renderer.RenderWarning($"Markdown render failed ({ex.GetType().Name}); response was not rendered.");
            }
        }

        _context.Conversation.AddTurn(ChatRole.Assistant, fullResponse);
        _synchronizedTurnCount = _context.Conversation.Turns.Count;
    }

    private IReadOnlyList<ChatMessage> BuildSessionInput(bool includeHistory)
    {
        if (includeHistory)
        {
            return _context.Conversation.BuildWireMessages();
        }

        // Slash commands can append turns without immediately sending them.
        return _context.Conversation.Turns
            .Skip(_synchronizedTurnCount)
            .Select(turn => new ChatMessage { Role = turn.Role, Content = turn.Content })
            .ToArray();
    }

    private async Task ResetNativeSessionAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _session.ResetAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _seedNativeSession = true;
            _synchronizedTurnCount = 0;
            var responsesSession = _responsesSession;
            _responsesSession = null;
            if (responsesSession is not null)
            {
                await responsesSession.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private async Task ProcessResponsesTurnAsync(string userInput, CancellationToken cancellationToken)
    {
        // Reject early: pending images on a non-multimodal model. Drop the
        // queue so the user isn't stuck in a perpetual reject loop, and skip
        // the turn entirely (no AddTurn, no daemon call).
        if (_context.PendingImages.Count > 0 && _context.Model.Type != ModelType.Multimodal)
        {
            try
            {
                MultimodalAttachmentGuard.RequireMultimodalModel(_context.Model);
            }
            catch (Foundry.Core.Errors.FoundryException ex)
            {
                _context.PendingImages.Clear();
                _context.Renderer.RenderError(ex);
                return;
            }
        }

        if (_responsesService is null)
        {
            // Should never happen in production — DI wires the gateway. Defensive
            // guard so unit tests that exercise the chat path without wiring
            // Responses surface a clear failure rather than NRE.
            _context.PendingImages.Clear();
            _context.Renderer.RenderError(new Foundry.Core.Errors.FoundryException(
                Foundry.Core.Errors.ErrorCode.InternalError,
                "Responses transport is not configured for this chat session."));
            return;
        }

        // Snapshot pending images for this turn; preserve them on failure so
        // retry works without re-/image. Drained on success.
        var pendingImagesForTurn = _context.PendingImages.ToArray();
        var turnAttachments = pendingImagesForTurn
            .Select(img => new ChatTurnAttachment(img.FileName, img.MimeType, img.WidthPx, img.HeightPx))
            .ToArray();

        var firstSwitch = _context.LastResponseId is null;
        var userTurn = _context.Conversation.AddTurn(ChatRole.User, userInput, turnAttachments);

        var input = BuildResponsesInput(pendingImagesForTurn, includeHistory: firstSwitch);

        using var perTurnCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var perTurnCancellation = _registerPerTurnCancellation(perTurnCts);
        GenerationResult result;

        try
        {
            try
            {
                _responsesSession ??= await _responsesService
                    .CreateSessionAsync(_context.Model.Id, perTurnCts.Token)
                    .ConfigureAwait(false);

                var collector = new GenerationStreamCollector(_timeProvider);
                result = await collector.CollectResponsesAsync(
                    _responsesSession.StreamResponseAsync(
                        input,
                        _context.LastResponseId,
                        _context.Options,
                        perTurnCts.Token),
                    _stream ? value => _streamConsole.Write(value) : null,
                    perTurnCts.Token).ConfigureAwait(false);
            }
            finally
            {
                if (_stream)
                {
                    _streamConsole.WriteLine();
                }
            }
        }
        catch (OperationCanceledException) when (perTurnCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _context.Conversation.RemoveTurn(userTurn);
            _context.Renderer.RenderInfo("Response cancelled.");
            return;
        }
        catch (Foundry.Core.Errors.FoundryException ex)
        {
            _context.Conversation.RemoveTurn(userTurn);
            _context.Renderer.RenderError(ex);
            return;
        }

        // Successful turn — commit state changes.
        _context.LastResponseId = result.ResponseId;
        var wasFirstSwitch = !_context.UseResponsesTransport;
        _context.UseResponsesTransport = true;
        _context.PendingImages.Clear();
        _context.RecordSuccessfulResult(result);

        if (wasFirstSwitch)
        {
            _context.Renderer.RenderInfo(
                "Switched to Responses transport to preserve image context — use /clear to reset.");
        }

        if (result.Refusal.Length > 0)
        {
            _context.Renderer.RenderWarning($"Model refused: {result.Refusal}");
        }

        var fullResponse = result.Text;
        if (fullResponse.Length == 0)
        {
            _synchronizedTurnCount = _context.Conversation.Turns.Count;
            return;
        }

        if (!_stream)
        {
            try
            {
                _context.MarkdownRenderer.Render(fullResponse);
            }
            catch (Exception ex)
            {
                _context.Renderer.RenderWarning($"Markdown render failed ({ex.GetType().Name}); response was not rendered.");
            }
        }

        _context.Conversation.AddTurn(ChatRole.Assistant, fullResponse);
        _synchronizedTurnCount = _context.Conversation.Turns.Count;
    }

    private IReadOnlyList<ResponseInputTurn> BuildResponsesInput(
        IReadOnlyList<ImageAttachment> imagesForLastTurn,
        bool includeHistory)
    {
        var wire = BuildSessionInput(includeHistory);
        var result = new List<ResponseInputTurn>(wire.Count);
        for (var i = 0; i < wire.Count; i++)
        {
            var msg = wire[i];
            var isLast = i == wire.Count - 1;
            var items = new List<ResponseInputItem>(1 + (isLast ? imagesForLastTurn.Count : 0));
            items.Add(new ResponseInputItem { Kind = ResponseInputItemKind.Text, Text = msg.Content });

            if (isLast)
            {
                foreach (var img in imagesForLastTurn)
                {
                    items.Add(new ResponseInputItem
                    {
                        Kind = ResponseInputItemKind.ImageBase64,
                        ImageMimeType = img.MimeType,
                        ImageBase64 = Convert.ToBase64String(img.Bytes),
                    });
                }
            }

            result.Add(new ResponseInputTurn { Role = msg.Role, Items = items });
        }

        return result;
    }

    internal static ResponseInputTurn BuildSingleUserTurn(string userInput, IReadOnlyList<ImageAttachment> images)
    {
        var items = new List<ResponseInputItem>(1 + images.Count)
        {
            new() { Kind = ResponseInputItemKind.Text, Text = userInput },
        };
        foreach (var img in images)
        {
            items.Add(new ResponseInputItem
            {
                Kind = ResponseInputItemKind.ImageBase64,
                ImageMimeType = img.MimeType,
                ImageBase64 = Convert.ToBase64String(img.Bytes),
            });
        }

        return new ResponseInputTurn { Role = ChatRole.User, Items = items };
    }

    private static IDisposable RegisterConsoleCancelHandler(CancellationTokenSource perTurnCts)
    {
        ArgumentNullException.ThrowIfNull(perTurnCts);

        ConsoleCancelEventHandler handler = (_, e) =>
        {
            e.Cancel = true;
            if (!perTurnCts.IsCancellationRequested)
            {
                perTurnCts.Cancel();
            }
        };

        Console.CancelKeyPress += handler;
        return new DelegateDisposable(() => Console.CancelKeyPress -= handler);
    }

    private sealed class DelegateDisposable : IDisposable
    {
        private readonly Action _dispose;
        private bool _disposed;

        public DelegateDisposable(Action dispose)
        {
            ArgumentNullException.ThrowIfNull(dispose);
            _dispose = dispose;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _dispose();
        }
    }
}
