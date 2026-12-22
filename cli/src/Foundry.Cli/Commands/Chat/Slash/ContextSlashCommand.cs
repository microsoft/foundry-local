// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Chat.Slash;

/// <summary>
/// <c>/context</c> — shows a compact context summary and meaningful last-turn
/// outcome. <c>/context details</c> adds last-turn metrics, cumulative known
/// usage, and per-message token estimates. Estimated token math uses the
/// chars/4 heuristic from <see cref="TokenEstimator"/>.
/// </summary>
internal sealed class ContextSlashCommand : IChatSlashCommand
{
    /// <summary>Conservative default when the catalog reports no value.</summary>
    private const long FallbackContextWindow = 4096;

    public string Name => "context";
    public string Usage => "/context [details]";
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description =>
        "Show estimated context; add 'details' for usage, timing, and per-message data.";

    public Task<SlashResult> ExecuteAsync(
        ChatSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var details = false;
        if (!string.IsNullOrWhiteSpace(argument))
        {
            if (!string.Equals(argument.Trim(), "details", StringComparison.OrdinalIgnoreCase))
            {
                context.Renderer.RenderError(new FoundryException(
                    ErrorCode.InvalidArgument,
                    "Usage: /context [details]",
                    hint: "Use /context for a summary or /context details for cumulative and per-message usage."));
                return Task.FromResult(SlashResult.Continue);
            }

            details = true;
        }

        if (context.PendingImages.Count > 0)
        {
            var names = string.Join(", ", context.PendingImages.Select(i => i.FileName));
            context.Renderer.RenderInfo($"Pending attachments: {names}");
        }

        var window = context.Model.ContextLength is > 0
            ? context.Model.ContextLength!.Value
            : FallbackContextWindow;

        var systemTokens = TokenEstimator.Estimate(context.Conversation.SystemPrompt);
        var turnTokens = TokenEstimator.Estimate(context.Conversation.Turns.Select(t => (string?)t.Content));
        var totalTokens = systemTokens + turnTokens;
        var pct = window <= 0 ? 0 : (int)Math.Min(100, Math.Round(100.0 * totalTokens / window));

        context.Renderer.RenderInfo(
            string.Create(CultureInfo.InvariantCulture,
                $"Model: {context.Model.Alias}  Estimated context: {totalTokens} / {window} tokens ({pct}%)"));

        var finishReason = GenerationMetricsWriter.FormatHumanFinishReason(context.LastFinishReason);
        if (details &&
            (context.LastUsage is not null ||
             context.LastTiming is not null ||
             finishReason is not null))
        {
            var parts = new List<string>(5);
            if (context.LastUsage is GenerationUsage last)
            {
                parts.Add(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Known usage {last.PromptTokens} prompt | {last.CompletionTokens} completion"));
            }
            else
            {
                parts.Add("Known usage unavailable");
            }

            if (finishReason is not null)
            {
                parts.Add(finishReason);
            }

            if (context.LastTiming is GenerationTiming timing)
            {
                parts.Add(GenerationMetricsWriter.FormatTiming(timing));
            }

            context.Renderer.RenderInfo($"Last turn: {string.Join(" | ", parts)}");
        }
        else if (finishReason is not null)
        {
            context.Renderer.RenderInfo($"Last turn: {finishReason}");
        }

        if (details)
        {
            if (context.HasCumulativeUsage)
            {
                var cumulative = context.CumulativeUsage;
                context.Renderer.RenderInfo(
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"Session known usage: {cumulative.PromptTokens} prompt | {cumulative.CompletionTokens} completion | {cumulative.TotalTokens} total"));
            }
            else
            {
                context.Renderer.RenderInfo("Session known usage: unavailable");
            }

            if (context.Conversation.Turns.Count > 0)
            {
                var rows = context.Conversation.Turns.Select((t, i) => new ContextRow(
                    (i + 1).ToString(CultureInfo.InvariantCulture),
                    RoleLabel(t.Role),
                    TokenEstimator.Estimate(t.Content).ToString(CultureInfo.InvariantCulture)));

                var columns = new[]
                {
                    new TableColumn<ContextRow>("#", static r => r.Index),
                    new TableColumn<ContextRow>("Role", static r => r.Role),
                    new TableColumn<ContextRow>("Tokens", static r => r.Tokens),
                };

                context.Renderer.RenderTable(rows, columns);
            }
        }

        if (pct >= 90)
        {
            context.Renderer.RenderWarning(
                "Context window is nearly full — consider /clear or /system to reset.");
        }

        return Task.FromResult(SlashResult.Continue);
    }

    private static string RoleLabel(ChatRole role) => role switch
    {
        ChatRole.System => "system",
        ChatRole.User => "user",
        ChatRole.Assistant => "assistant",
        ChatRole.Tool => "tool",
        _ => role.ToString().ToLowerInvariant(),
    };

    private sealed record ContextRow(string Index, string Role, string Tokens);
}
