// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Models;
using Foundry.Cli.Commands.Transcribe;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.Cli.Commands.Run;

/// <summary>
/// Builds the top-level <c>foundry run</c> command - a smart router that
/// resolves the requested model and dispatches to the chat session loop
/// (text/code/reasoning models) or the transcribe session loop (speech
/// models) without forcing the user to know which one they need.
/// <para>
/// Routing is decided <em>before</em> the download path so a user who
/// accidentally points <c>run</c> at a 1.5&#160;GB Whisper model isn't
/// charged a doomed pull before the redirect.
/// </para>
/// </summary>
internal static class RunCommandTree
{
    internal static Command Build(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        ArgumentNullException.ThrowIfNull(serviceFactory);

        var command = new Command(
            "run",
            "Run a model with automatic routing to chat or transcription");

        var modelArgument = new Argument<string?>("model")
        {
            Description = "Model alias, variant id, or model id. Omit to choose from an interactive picker.",
            Arity = ArgumentArity.ZeroOrOne,
        };

        var systemOption = new Option<string?>("--system", "-s")
        {
            Description = "System prompt for chat models.",
            HelpName = "prompt",
        };

        var noStreamOption = new Option<bool>("--no-stream")
        {
            Description = "Render chat responses after completion instead of streaming tokens.",
        };

        command.Add(modelArgument);
        command.Add(systemOption);
        command.Add(noStreamOption);

        command.SetAction((parseResult, ct) => RunAsync(
            parseResult, serviceFactory, modelArgument, systemOption, noStreamOption, ct));

        return command;
    }

    private static async Task<int> RunAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Argument<string?> modelArgument,
        Option<string?> systemOption,
        Option<bool> noStreamOption,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var verbose = parseResult.GetValue(Program.VerboseOption);
        var requested = parseResult.GetValue(modelArgument);
        var systemPrompt = parseResult.GetValue(systemOption);
        var noStream = parseResult.GetValue(noStreamOption);

        // run is fundamentally interactive - JSON would have nothing to
        // render. Mirror chat/transcribe so scripts get a deterministic
        // exit code instead of a hung session.
        if (outputMode == OutputMode.Json)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "'foundry run' is interactive and does not support --output json.",
                hint: "Use 'foundry complete' for one-shot, scriptable text generation.");
        }

        using var consoleCancellation = new InteractiveConsoleCancellationScope(cancellationToken);
        var interactiveCancellationToken = consoleCancellation.Token;
        await using var sp = serviceFactory(outputMode);
        var catalog = sp.GetRequiredService<IModelCatalogService>();
        var prompts = sp.GetRequiredService<IPromptService>();

        if (string.IsNullOrWhiteSpace(requested))
        {
            // Expose every model type that `run` can execute. Unsupported
            // types (for example embeddings) stay out of the picker but are
            // still rejected explicitly below if the user types one directly.
            requested = await ModelCommandTree.PickVariantAsync(
                catalog,
                prompts,
                "Select a model to run:",
                interactiveCancellationToken,
                filter: IsRunnableModelType).ConfigureAwait(false);
        }

        var detail = await ModelResolution.ResolveOrSuggestAsync(
            catalog, prompts, outputMode, requested, interactiveCancellationToken).ConfigureAwait(false);

        if (detail.Type == ModelType.Speech)
        {
            // Speech path. --system / --no-stream are silently ignored -
            // they don't apply to transcription. We could warn, but the
            // smart-router contract is that `run <speech>` Just Works.
            return await TranscribeCommandTree.RunTranscribeSessionAsync(
                sp, detail, language: null,
                consoleCancellation.RegisterActiveOperation,
                interactiveCancellationToken).ConfigureAwait(false);
        }

        if (detail.Type != ModelType.Chat && detail.Type != ModelType.Multimodal)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"'{detail.Alias}' is a {ModelDisplay.FormatType(detail.Type)} model and can't be used with 'foundry run'.",
                hint: "Use 'foundry model list --type chat', '--type multimodal', or '--type speech' to find runnable models.");
        }

        return await ChatCommandTree.RunChatSessionAsync(
            sp,
            detail,
            outputMode,
            systemPrompt,
            noStream,
            maxTokens: null,
            temperature: null,
            pendingImages: null,
            verbose,
            consoleCancellation.RegisterActiveOperation,
            interactiveCancellationToken).ConfigureAwait(false);
    }

    private static bool IsRunnableModelType(ModelVariantRow model) =>
        model.Type is ModelType.Chat or ModelType.Speech or ModelType.Multimodal;
}
