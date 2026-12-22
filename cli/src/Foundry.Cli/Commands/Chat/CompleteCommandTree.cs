// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using System.Text.Json.Serialization;
using Foundry.Cli.Commands.Chat.Images;
using Foundry.Cli.Commands.Models;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Foundry.Cli.Commands.Chat;

/// <summary>
/// <c>foundry complete</c> — one-shot text completion. Doesn't enter a
/// REPL; doesn't keep history; mirrors the <c>chat</c> resolution and
/// model-loading flow but emits exactly one assistant message.
/// </summary>
internal static class CompleteCommandTree
{
    private const int DefaultMaxTokens = 500;

    internal static Command Build(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        ArgumentNullException.ThrowIfNull(serviceFactory);

        var command = new Command("complete", "Generate one stateless text completion");

        var modelArgument = new Argument<string>("model")
        {
            Description = "Model alias, variant id, or model id.",
        };
        var promptArgument = new Argument<string>("prompt")
        {
            Description = "Prompt text to send to the model.",
        };

        var streamOption = new Option<bool>("--stream", "-s")
        {
            Description = "Stream tokens as they arrive. By default, output is rendered once at the end.",
        };
        var maxTokensOption = new Option<int>("--max-tokens", "-m")
        {
            Description = $"Maximum tokens to generate (default {DefaultMaxTokens}).",
            DefaultValueFactory = _ => DefaultMaxTokens,
            HelpName = "count",
        };
        var temperatureOption = new Option<double?>("--temperature", "-t")
        {
            Description = "Sampling temperature in [0.0, 1.0].",
            HelpName = "value",
        };

        var imageOption = new Option<string[]>("--image")
        {
            Description = "Attach a local image file to the prompt. Requires a multimodal model. Repeat --image to attach multiple files.",
            Arity = ArgumentArity.OneOrMore,
            // One path per --image occurrence. AllowMultipleArgumentsPerToken=false
            // stops the option from swallowing the positional <prompt>, and
            // OneOrMore rejects a bare `--image` with no path (instead of silently
            // treating it as "no image"). Repeat --image to attach several files.
            AllowMultipleArgumentsPerToken = false,
            HelpName = "path",
        };

        command.Add(modelArgument);
        command.Add(promptArgument);
        command.Add(streamOption);
        command.Add(maxTokensOption);
        command.Add(temperatureOption);
        command.Add(imageOption);

        command.SetAction((parseResult, ct) => RunAsync(
            parseResult, serviceFactory,
            modelArgument, promptArgument,
            streamOption, maxTokensOption, temperatureOption, imageOption,
            ct));

        return command;
    }

    private static async Task<int> RunAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Argument<string> modelArgument,
        Argument<string> promptArgument,
        Option<bool> streamOption,
        Option<int> maxTokensOption,
        Option<double?> temperatureOption,
        Option<string[]> imageOption,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var verbose = parseResult.GetValue(Program.VerboseOption);
        var requested = parseResult.GetValue(modelArgument)!;
        var prompt = parseResult.GetValue(promptArgument)!;
        var stream = parseResult.GetValue(streamOption);
        var maxTokens = parseResult.GetValue(maxTokensOption);
        var temperature = parseResult.GetValue(temperatureOption);
        var imagePaths = parseResult.GetValue(imageOption) ?? Array.Empty<string>();

        if (maxTokens <= 0)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"--max-tokens must be greater than zero (got {maxTokens}).");
        }

        if (temperature is double t && (double.IsNaN(t) || t < 0d || t > 1d))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"--temperature must be in [0.0, 1.0] (got {t.ToString(CultureInfo.InvariantCulture)}).");
        }

        await using var sp = serviceFactory(outputMode);
        var catalog = sp.GetRequiredService<IModelCatalogService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();
        var prompts = sp.GetRequiredService<IPromptService>();
        var chatService = sp.GetRequiredService<IChatService>();

        var detail = await ModelResolution.ResolveOrSuggestAsync(
            catalog, prompts, outputMode, requested, cancellationToken).ConfigureAwait(false);

        // Speech model? Redirect BEFORE the download path — see chat command.
        ChatModelRedirect.GuardChatTarget(detail);

        var attachments = ImageOptionParser.ResolveAndValidate(imagePaths, detail);

        await ModelPreparation.EnsureCachedAndLoadedAsync(sp, catalog, detail, cancellationToken)
            .ConfigureAwait(false);

        var options = new ChatCompletionOptions
        {
            MaxTokens = maxTokens,
            Temperature = temperature,
        };

        var ansiConsole = sp.GetService<IAnsiConsole>() ?? Output.AnsiConsoleFactory.Create();
        var collector = new GenerationStreamCollector(
            sp.GetService<TimeProvider>() ?? TimeProvider.System);
        Action<string>? renderStream = stream && outputMode != OutputMode.Json
            ? value => ansiConsole.Write(value)
            : null;
        GenerationResult result;

        try
        {
            if (attachments.Count > 0)
            {
                // Vision models can't be reached through the FFI chat client; route
                // this one-shot turn through the Responses transport instead.
                var responsesService = sp.GetRequiredService<IResponsesService>();
                await using var responsesSession = await responsesService.CreateSessionAsync(detail.Id, cancellationToken).ConfigureAwait(false);

                var turn = Foundry.Cli.Commands.Chat.ChatLoop.BuildSingleUserTurn(prompt, attachments);
                result = await collector.CollectResponsesAsync(
                    responsesSession.StreamResponseAsync(
                        new[] { turn },
                        previousResponseId: null,
                        options,
                        cancellationToken),
                    renderStream,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await using var session = await chatService.CreateSessionAsync(detail.Id, cancellationToken).ConfigureAwait(false);

                var messages = new[]
                {
                    new ChatMessage { Role = ChatRole.User, Content = prompt },
                };

                result = await collector.CollectChatAsync(
                    session.StreamCompletionAsync(messages, options, cancellationToken),
                    renderStream,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (stream && outputMode != OutputMode.Json)
            {
                ansiConsole.WriteLine();
            }
        }

        if (result.Refusal.Length > 0)
        {
            if (outputMode != OutputMode.Json)
            {
                renderer.RenderWarning($"Model refused: {result.Refusal}");
            }
        }

        var responseText = result.Text.Length > 0 ? result.Text : result.Refusal;

        if (outputMode == OutputMode.Json)
        {
            var usage = result.Usage is null
                ? null
                : new CompleteCommandUsage(
                    result.Usage.PromptTokens,
                    result.Usage.CompletionTokens,
                    result.Usage.TotalTokens);
            renderer.RenderJson(
                new CompleteCommandResponse(detail.Id, responseText, result.FinishReason, usage),
                CompleteCommandJsonContext.Default.CompleteCommandResponse);
        }
        else
        {
            if (!stream && result.Text.Length > 0)
            {
                var markdown = sp.GetService<Markdown.IChatMarkdownRenderer>()
                    ?? new Markdown.SpectreChatMarkdownRenderer(ansiConsole);
                markdown.Render(result.Text);
            }
        }

        if (verbose && outputMode != OutputMode.Json)
        {
            var metrics = sp.GetService<GenerationMetricsWriter>()
                ?? new GenerationMetricsWriter(Console.Error);
            metrics.Write(result);
        }

        return 0;
    }
}

/// <summary>JSON envelope for <c>foundry complete --output json</c>.</summary>
internal sealed record CompleteCommandResponse(
    string Model,
    string Text,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? FinishReason = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    CompleteCommandUsage? Usage = null);

internal sealed record CompleteCommandUsage(
    long PromptTokens,
    long CompletionTokens,
    long TotalTokens);
