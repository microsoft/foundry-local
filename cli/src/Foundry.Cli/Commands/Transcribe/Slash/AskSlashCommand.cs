// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Errors;

namespace Foundry.Cli.Commands.Transcribe.Slash;

/// <summary>
/// <c>/ask &lt;prompt&gt;</c> — generic post-processor. The user supplies
/// the instruction (refine, translate, bullet, extract action items, …);
/// the helper bundles it with the most recent finalized transcript and
/// streams the chat-model response.
/// </summary>
internal sealed class AskSlashCommand : ITranscribeSlashCommand
{
    internal const string SystemPrompt =
        "You are a helpful assistant. The user supplies an instruction and a " +
        "transcript captured from speech. Apply the instruction to the transcript. " +
        "Do not add any preamble such as 'Sure, here is...'. Preserve names, " +
        "numbers, and decisions verbatim unless the instruction asks otherwise.";

    public string Name => "ask";
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "Ask a chat model to do something with the transcript (e.g. /ask refine grammar).";

    public async Task<TranscribeSlashResult> ExecuteAsync(
        TranscribeSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(argument))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "Usage: /ask <instruction>",
                hint: "Example: /ask Refine the grammar and remove filler words.");
        }

        await TranscribePostProcessor
            .RunAsync(context, "ask", SystemPrompt, argument.Trim(), cancellationToken)
            .ConfigureAwait(false);
        return TranscribeSlashResult.Continue;
    }
}
