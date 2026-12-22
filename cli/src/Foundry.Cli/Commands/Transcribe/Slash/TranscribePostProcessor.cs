// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Models;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Spectre.Console;

namespace Foundry.Cli.Commands.Transcribe.Slash;

/// <summary>
/// Shared engine behind <c>/summarize</c> and <c>/ask</c>. Lazily resolves
/// the chat model on first use (cached on the session context for every
/// subsequent invocation), opens an <see cref="IChatSession"/>, streams the
/// response to the AnsiConsole, captures the full text into
/// <see cref="TranscribeSessionContext.LastModelOutput"/>, and disposes the
/// session.
/// </summary>
internal static class TranscribePostProcessor
{
    /// <summary>
    /// Pulls the most-recent finalized transcript from the session and runs
    /// it through the chat model behind a system + user prompt. Returns the
    /// generated text, or <see langword="null"/> when the call failed or
    /// was cancelled (the helper has already surfaced an error / info to
    /// the status sink in that case).
    /// </summary>
    public static async Task<string?> RunAsync(
        TranscribeSessionContext context,
        string label,
        string systemPrompt,
        string userInstruction,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        ArgumentException.ThrowIfNullOrWhiteSpace(systemPrompt);
        ArgumentNullException.ThrowIfNull(userInstruction);

        var services = context.PostProcess
            ?? throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"/{label} is unavailable in this context.",
                hint: "Run /" + label + " from a normal `foundry transcribe` session.");

        // Recording-in-progress guard — operating on an in-flight transcript
        // would either send empty text or race the accumulator.
        if (context.Controller.State != RecordingState.Idle)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Cannot /{label} while recording is in progress.",
                hint: "Release Space (or type /stop) to finalize the transcript first.");
        }

        var transcript = context.LastFinalTranscript;
        if (string.IsNullOrWhiteSpace(transcript))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "No transcript available yet.",
                hint: TranscribeInputUx.EmptyTranscriptHint(context.MicSupported));
        }

        // Resolve the chat model. First call shows the picker; subsequent
        // calls reuse the cached choice.
        ModelDetail chatModel;
        try
        {
            chatModel = await EnsureChatModelAsync(context, services, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (FoundryException ex)
        {
            context.StatusRenderer.RenderError(ex);
            return null;
        }

        // Build the wire messages: system role anchors behaviour, user
        // role carries instruction + transcript. We bundle the transcript
        // into the user turn (rather than a second user message) so models
        // that only attend to the last user message still see it.
        var userBody = string.IsNullOrWhiteSpace(userInstruction)
            ? $"Transcript:\n{transcript}"
            : $"{userInstruction.Trim()}\n\nTranscript:\n{transcript}";

        var messages = new[]
        {
            new ChatMessage { Role = ChatRole.System, Content = systemPrompt },
            new ChatMessage { Role = ChatRole.User, Content = userBody },
        };

        context.StatusRenderer.RenderInfo($"{Capitalize(label)} via '{chatModel.Alias}'...");

        // Per-turn cancellation so Ctrl+C aborts the post-processing call
        // without tearing down the parent transcribe session.
        using var perTurnCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var perTurnCancellation = services.RegisterPerTurnCancellation(perTurnCts);

        try
        {
            await using var session = await services.ChatService
                .CreateSessionAsync(chatModel.Id, perTurnCts.Token).ConfigureAwait(false);
            var collector = new GenerationStreamCollector(TimeProvider.System);
            var result = await collector.CollectChatAsync(
                session.StreamCompletionAsync(messages, options: null, perTurnCts.Token),
                value => services.AnsiConsole.Write(value),
                perTurnCts.Token).ConfigureAwait(false);
            services.AnsiConsole.WriteLine();

            var fullResponse = result.Text;
            if (fullResponse.Length == 0)
            {
                context.StatusRenderer.RenderWarning($"/{label} returned an empty response.");
                return null;
            }

            context.SetLastModelOutput(fullResponse, transcript);
            return fullResponse;
        }
        catch (OperationCanceledException)
        {
            services.AnsiConsole.WriteLine();
            context.StatusRenderer.RenderInfo($"/{label} cancelled.");
            return null;
        }
        catch (FoundryException ex)
        {
            services.AnsiConsole.WriteLine();
            context.StatusRenderer.RenderError(ex);
            return null;
        }
        catch (Exception ex)
        {
            services.AnsiConsole.WriteLine();
            context.StatusRenderer.RenderError(ErrorClassifier.Classify(ex));
            return null;
        }
    }

    private static async Task<ModelDetail> EnsureChatModelAsync(
        TranscribeSessionContext context,
        TranscribePostProcessServices services,
        CancellationToken cancellationToken)
    {
        if (context.PostProcessChatModel is { } cached)
        {
            return cached;
        }

        // Filter to chat-capable models. Multimodal models can satisfy
        // text chat; embeddings, speech, and unknown task types cannot.
        var variantId = await ModelCommandTree.PickVariantAsync(
            services.Catalog,
            services.Prompts,
            "Select a chat model for post-processing:",
            cancellationToken,
            filter: v => v.Type is ModelType.Chat or ModelType.Multimodal).ConfigureAwait(false);

        var detail = await ModelResolution.ResolveOrSuggestAsync(
            services.Catalog,
            services.Prompts,
            OutputMode.Text,
            variantId,
            cancellationToken).ConfigureAwait(false);

        // Make sure the chat model is downloaded + loaded before we open a
        // chat session against it. The factory wires this to
        // ModelPreparation.EnsureCachedAndLoadedAsync so the download-progress
        // widget matches `foundry chat`.
        await services.EnsureModelLoadedAsync(detail, cancellationToken).ConfigureAwait(false);

        context.PostProcessChatModel = detail;
        return detail;
    }

    private static string Capitalize(string s) =>
        string.IsNullOrEmpty(s) ? s : char.ToUpperInvariant(s[0]) + s[1..];
}
