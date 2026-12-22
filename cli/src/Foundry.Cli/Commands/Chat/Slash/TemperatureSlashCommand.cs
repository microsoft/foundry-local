// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Globalization;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Commands.Chat.Slash;

/// <summary>
/// <c>/temperature [value]</c> — show or set the sampling temperature for
/// every subsequent completion in this session. Pass an empty argument
/// (or <c>default</c>) to clear the override and fall back to the model's
/// own default.
/// </summary>
internal sealed class TemperatureSlashCommand : IChatSlashCommand
{
    public string Name => "temperature";
    public string Usage => "/temperature [<0.0-1.0>|default]";
    public IReadOnlyList<string> Aliases => new[] { "temp" };
    public string Description => "Show or set the sampling temperature ([0.0, 1.0]; 'default' to clear).";

    public Task<SlashResult> ExecuteAsync(
        ChatSessionContext context,
        string argument,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(argument))
        {
            var current = context.Options.Temperature is double t
                ? t.ToString("0.##", CultureInfo.InvariantCulture)
                : "default";
            context.Renderer.RenderInfo($"Temperature: {current}");
            return Task.FromResult(SlashResult.Continue);
        }

        if (string.Equals(argument, "default", StringComparison.OrdinalIgnoreCase))
        {
            context.Options = new ChatCompletionOptions
            {
                MaxTokens = context.Options.MaxTokens,
                Temperature = null,
            };
            context.Renderer.RenderSuccess("Temperature reset to model default.");
            return Task.FromResult(SlashResult.Continue);
        }

        if (!double.TryParse(argument, NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            || double.IsNaN(value) || value < 0d || value > 1d)
        {
            context.Renderer.RenderError(new FoundryException(
                ErrorCode.InvalidArgument,
                $"Temperature must be a number in [0.0, 1.0] (got '{argument}').",
                hint: "Try /temperature 0.7 or /temperature default."));
            return Task.FromResult(SlashResult.Continue);
        }

        context.Options = new ChatCompletionOptions
        {
            MaxTokens = context.Options.MaxTokens,
            Temperature = value,
        };
        context.Renderer.RenderSuccess(
            $"Temperature set to {value.ToString("0.##", CultureInfo.InvariantCulture)}.");
        return Task.FromResult(SlashResult.Continue);
    }
}
