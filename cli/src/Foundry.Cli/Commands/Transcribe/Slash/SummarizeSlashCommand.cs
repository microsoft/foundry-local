// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

namespace Foundry.Cli.Commands.Transcribe.Slash;

/// <summary>
/// <c>/summarize</c> — runs the most recent finalized transcript through
/// the post-processing chat model with a fixed summarization prompt.
/// Streams the output to the AnsiConsole and stashes the full text on
/// <see cref="TranscribeSessionContext.LastModelOutput"/> so a follow-up
/// <c>/copy</c> picks it up.
/// </summary>
internal sealed class SummarizeSlashCommand : ITranscribeSlashCommand
{
    // Concise + structured. The "no preamble" guidance is the single most
    // useful clause — it suppresses the typical "Sure, here is a
    // summary..." opener that wastes tokens and looks unprofessional.
    internal const string SystemPrompt =
        "You are a concise summarization assistant. Summarize the user's transcript " +
        "in clear prose. Do not add any preamble such as 'Here is a summary'. Use " +
        "short bullet points only when the content is naturally a list (e.g. action " +
        "items, decisions). Preserve names, numbers, and decisions verbatim.";

    private const string UserInstruction =
        "Summarize the following transcript.";

    public string Name => "summarize";
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "Summarize the most recent transcript with a chat model.";

    public async Task<TranscribeSlashResult> ExecuteAsync(
        TranscribeSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await TranscribePostProcessor
            .RunAsync(context, "summarize", SystemPrompt, UserInstruction, cancellationToken)
            .ConfigureAwait(false);
        return TranscribeSlashResult.Continue;
    }
}
