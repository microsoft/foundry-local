// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Chat.Slash;

/// <summary>
/// <c>/max-tokens [value]</c> — show or set the maximum tokens the model
/// will generate per turn. Pass an empty argument (or <c>default</c>) to
/// clear the override and fall back to the model's own default.
/// </summary>
internal sealed class MaxTokensSlashCommand : IChatSlashCommand
{
    public string Name => "max-tokens";
    public string Usage => "/max-tokens [<positive integer>|default]";
    public IReadOnlyList<string> Aliases => Array.Empty<string>();
    public string Description => "Show or set the per-turn token cap (positive integer; 'default' to clear).";

    public Task<SlashResult> ExecuteAsync(
        ChatSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(argument))
        {
            var current = context.Options.MaxTokens is int n
                ? n.ToString(CultureInfo.InvariantCulture)
                : "default";
            context.Renderer.RenderInfo($"Max tokens: {current}");
            return Task.FromResult(SlashResult.Continue);
        }

        if (string.Equals(argument, "default", StringComparison.OrdinalIgnoreCase))
        {
            context.Options = new ChatCompletionOptions
            {
                MaxTokens = null,
                Temperature = context.Options.Temperature,
            };
            context.Renderer.RenderSuccess("Max tokens reset to model default.");
            return Task.FromResult(SlashResult.Continue);
        }

        if (!int.TryParse(argument, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            || value <= 0)
        {
            context.Renderer.RenderError(new FoundryException(
                ErrorCode.InvalidArgument,
                $"Max tokens must be a positive integer (got '{argument}').",
                hint: "Try /max-tokens 500 or /max-tokens default."));
            return Task.FromResult(SlashResult.Continue);
        }

        context.Options = new ChatCompletionOptions
        {
            MaxTokens = value,
            Temperature = context.Options.Temperature,
        };
        context.Renderer.RenderSuccess(
            $"Max tokens set to {value.ToString(CultureInfo.InvariantCulture)}.");
        return Task.FromResult(SlashResult.Continue);
    }
}
