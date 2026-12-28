// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using System.Globalization;
using Foundry.Cli.Commands.Chat.Images;
using Foundry.Cli.Commands.Chat.Input;
using Foundry.Cli.Commands.Chat.Markdown;
using Foundry.Cli.Commands.Chat.Slash;
using Foundry.Cli.Commands.Models;
using Foundry.Cli.Commands.Transcribe;
using Foundry.Cli.Commands.Transcribe.Input;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Platform;
using Foundry.Core.Platform.Audio;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Foundry.Cli.Commands.Chat;

/// <summary>
/// Builds the top-level <c>foundry chat</c> command. The handler resolves
/// the model, ensures it is downloaded + loaded, then enters a
/// <see cref="ChatLoop"/>.
/// </summary>
internal static class ChatCommandTree
{
    internal static Command Build(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        ArgumentNullException.ThrowIfNull(serviceFactory);

        var command = new Command("chat", "Start an interactive local chat session");

        var modelArgument = new Argument<string?>("model")
        {
            Description = "Model alias, variant id, or model id. Omit to choose from an interactive picker.",
            Arity = ArgumentArity.ZeroOrOne,
        };

        var systemOption = new Option<string?>("--system", "-s")
        {
            Description = "System prompt for the conversation.",
            HelpName = "prompt",
        };

        var noStreamOption = new Option<bool>("--no-stream")
        {
            Description = "Render each response after it completes instead of streaming tokens.",
        };

        var maxTokensOption = new Option<int?>("--max-tokens", "-m")
        {
            Description = "Maximum tokens per turn. Can also be changed mid-session via /max-tokens.",
            HelpName = "count",
        };

        var temperatureOption = new Option<double?>("--temperature", "-t")
        {
            Description = "Sampling temperature in [0.0, 1.0]. Can also be changed mid-session via /temperature.",
            HelpName = "value",
        };

        var imageOption = new Option<string[]>("--image")
        {
            Description = "Attach a local image file to the first user turn. Requires a multimodal model. Repeatable.",
            Arity = ArgumentArity.ZeroOrMore,
            AllowMultipleArgumentsPerToken = true,
            HelpName = "path",
        };

        command.Add(modelArgument);
        command.Add(systemOption);
        command.Add(noStreamOption);
        command.Add(maxTokensOption);
        command.Add(temperatureOption);
        command.Add(imageOption);

        command.SetAction((parseResult, ct) => RunAsync(
            parseResult, serviceFactory, modelArgument, systemOption, noStreamOption,
            maxTokensOption, temperatureOption, imageOption, ct));

        return command;
    }

    private static async Task<int> RunAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Argument<string?> modelArgument,
        Option<string?> systemOption,
        Option<bool> noStreamOption,
        Option<int?> maxTokensOption,
        Option<double?> temperatureOption,
        Option<string[]> imageOption,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var verbose = parseResult.GetValue(Program.VerboseOption);
        var requested = parseResult.GetValue(modelArgument);
        var systemPrompt = parseResult.GetValue(systemOption);
        var noStream = parseResult.GetValue(noStreamOption);
        var maxTokens = parseResult.GetValue(maxTokensOption);
        var temperature = parseResult.GetValue(temperatureOption);
        var imagePaths = parseResult.GetValue(imageOption) ?? Array.Empty<string>();

        if (maxTokens is int mt && mt <= 0)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"--max-tokens must be greater than zero (got {mt}).");
        }

        if (temperature is double t && (double.IsNaN(t) || t < 0d || t > 1d))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"--temperature must be in [0.0, 1.0] (got {t.ToString(CultureInfo.InvariantCulture)}).");
        }

        // chat is fundamentally interactive — JSON mode would have nothing
        // to render. Mirror the model commands' "argument required" path
        // so scripts get a deterministic exit rather than a hung session.
        if (outputMode == OutputMode.Json)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "'foundry chat' is interactive and does not support --output json.",
                hint: "Use 'foundry complete' for one-shot, scriptable text generation.");
        }

        using var consoleCancellation = new InteractiveConsoleCancellationScope(cancellationToken);
        var interactiveCancellationToken = consoleCancellation.Token;
        await using var sp = serviceFactory(outputMode);
        var catalog = sp.GetRequiredService<IModelCatalogService>();
        var prompts = sp.GetRequiredService<IPromptService>();

        if (string.IsNullOrWhiteSpace(requested))
        {
            // Speech models can't satisfy chat — exclude them from the
            // picker so the user can't accidentally pick one. The same
            // ChatModelRedirect guard below catches an explicitly
            // typed speech model alias.
            requested = await ModelCommandTree.PickVariantAsync(
                catalog, prompts, "Select a model to chat with:", interactiveCancellationToken,
                filter: v => v.Type is ModelType.Chat or ModelType.Multimodal).ConfigureAwait(false);
        }

        var detail = await ModelResolution.ResolveOrSuggestAsync(
            catalog, prompts, outputMode, requested, interactiveCancellationToken).ConfigureAwait(false);

        // Speech models cannot satisfy chat — short-circuit BEFORE the
        // download path so the user doesn't pay for a doomed pull.
        ChatModelRedirect.GuardChatTarget(detail);

        var pendingImages = ImageOptionParser.ResolveAndValidate(imagePaths, detail);

        return await RunChatSessionAsync(
            sp,
            detail,
            outputMode,
            systemPrompt,
            noStream,
            maxTokens,
            temperature,
            pendingImages,
            verbose,
            consoleCancellation.RegisterActiveOperation,
            interactiveCancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Post-resolution chat session entry. Encapsulates ensure-cached-and-loaded,
    /// session creation, and the ChatLoop wiring so that <c>foundry chat</c> and
    /// <c>foundry run</c> share one implementation.
    /// </summary>
    /// <remarks>
    /// Caller is responsible for resolving <paramref name="detail"/> and for
    /// applying any pre-flight guards (e.g.
    /// <see cref="ChatModelRedirect.GuardChatTarget"/>). The helper assumes
    /// the model is already a chat-capable model.
    /// </remarks>
    internal static Task<int> RunChatSessionAsync(
        ServiceProvider sp,
        ModelDetail detail,
        OutputMode outputMode,
        string? systemPrompt,
        bool noStream,
        int? maxTokens,
        double? temperature,
        IReadOnlyList<ImageAttachment>? pendingImages,
        CancellationToken cancellationToken) =>
        RunChatSessionAsync(
            sp,
            detail,
            outputMode,
            systemPrompt,
            noStream,
            maxTokens,
            temperature,
            pendingImages,
            verbose: false,
            registerPerTurnCancellation: null,
            cancellationToken);

    internal static async Task<int> RunChatSessionAsync(
        ServiceProvider sp,
        ModelDetail detail,
        OutputMode outputMode,
        string? systemPrompt,
        bool noStream,
        int? maxTokens,
        double? temperature,
        IReadOnlyList<ImageAttachment>? pendingImages,
        bool verbose,
        Func<CancellationTokenSource, IDisposable>? registerPerTurnCancellation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sp);
        ArgumentNullException.ThrowIfNull(detail);

        var catalog = sp.GetRequiredService<IModelCatalogService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();
        var prompts = sp.GetRequiredService<IPromptService>();
        var chatService = sp.GetRequiredService<IChatService>();
        var responsesService = sp.GetRequiredService<IResponsesService>();

        await ModelPreparation.EnsureCachedAndLoadedAsync(sp, catalog, detail, cancellationToken).ConfigureAwait(false);

        await using var session = await chatService.CreateSessionAsync(detail.Id, cancellationToken).ConfigureAwait(false);

        var conversation = new ChatConversation();
        conversation.SetSystemPrompt(systemPrompt);

        var ansiConsole = sp.GetService<IAnsiConsole>() ?? Output.AnsiConsoleFactory.Create();
        var markdown = sp.GetService<IChatMarkdownRenderer>() ?? new SpectreChatMarkdownRenderer(ansiConsole);
        var inputReader = sp.GetService<IChatInputReader>() ?? new SpectreChatInputReader();
        var audio = sp.GetRequiredService<IAudioService>();
        var mic = sp.GetRequiredService<IMicrophoneCapture>();
        var transcribeRenderer = sp.GetService<ITranscribeRenderer>()
            ?? new SpectreTranscribeRenderer(
                ansiConsole,
                SpectreTranscribeRenderer.DefaultDebounceMs,
                promoteTranscriptOnStop: true,
                appendInterimDeltas: true,
                stayOnLineAfterStop: true);
        await using var keyReader = sp.GetService<IKeyEventReader>() ?? TranscribeCommandTree.CreateKeyReader();
        var dictation = new DictateOnceService(audio, mic, transcribeRenderer, keyReader);
        var voice = CreateVoiceStateIfSupported(
            mic,
            catalog,
            prompts,
            outputMode,
            (voiceModel, ct) => ModelPreparation.EnsureCachedAndLoadedAsync(sp, catalog, voiceModel, ct),
            dictation);
        // IPlatformService is optional here: minimal test containers may omit
        // it. /copy degrades gracefully when null (renders an "unavailable"
        // error) instead of failing chat session startup.
        var platform = sp.GetService<IPlatformService>();
        var router = BuildSlashCommandRouter(voice, platform, detail.Type);

        var context = new ChatSessionContext(
            conversation,
            renderer,
            markdown,
            router,
            detail,
            options: new ChatCompletionOptions { MaxTokens = maxTokens, Temperature = temperature });

        renderer.RenderActionHeader("Chatting", detail.Alias);
        // First-time discovery hint: surface slash commands once at session
        // start instead of polluting every prompt with `/help` in the
        // placeholder. Cheap and out of the way after the first session.
        renderer.RenderInfo("Type /help to see chat commands, /exit to quit.");
        if (systemPrompt is not null)
        {
            renderer.RenderInfo("System prompt set.");
        }
        if (pendingImages is { Count: > 0 })
        {
            foreach (var image in pendingImages)
            {
                context.PendingImages.Add(image);
            }
        }

        var loop = new ChatLoop(
            inputReader,
            session,
            context,
            ansiConsole,
            stream: !noStream,
            registerPerTurnCancellation: registerPerTurnCancellation,
            voice: voice,
            responsesService: responsesService,
            timeProvider: sp.GetService<TimeProvider>() ?? TimeProvider.System);
        await loop.RunAsync(cancellationToken).ConfigureAwait(false);
        renderer.RenderInfo("Chat session ended.");
        return 0;
    }

    /// <summary>
    /// Builds a <see cref="ChatVoiceSessionState"/> when the host has a
    /// working microphone capture implementation, or returns <c>null</c> so
    /// the chat loop never advertises voice features (and the
    /// <c>Hold Space</c> prompt is never shown) on builds where recording
    /// can't succeed. Centralising the decision here means
    /// <see cref="BuildSlashCommandRouter"/> doesn't need to know about mic
    /// support — it already gates <c>/voice</c> on a non-null voice state.
    /// </summary>
    internal static ChatVoiceSessionState? CreateVoiceStateIfSupported(
        IMicrophoneCapture mic,
        IModelCatalogService catalog,
        IPromptService prompts,
        OutputMode outputMode,
        Func<ModelDetail, CancellationToken, Task> ensureLoadedAsync,
        DictateOnceService dictation)
    {
        ArgumentNullException.ThrowIfNull(mic);
        if (!mic.IsSupported)
        {
            return null;
        }

        return new ChatVoiceSessionState(catalog, prompts, outputMode, ensureLoadedAsync, dictation);
    }

    /// <summary>
    /// Builds the slash-command registry shared by every chat session.
    /// Order here is the order <c>/help</c> displays. <c>/image</c> is only
    /// registered when <paramref name="modelType"/> is
    /// <see cref="ModelType.Multimodal"/>; on other models the command is
    /// hidden from <c>/help</c> and dispatch falls through to the
    /// unknown-command path.
    /// </summary>
    internal static SlashCommandRouter BuildSlashCommandRouter(
        ChatVoiceSessionState? voice = null,
        IPlatformService? platform = null,
        ModelType? modelType = null)
    {
        var router = new SlashCommandRouter()
            .Register(new HelpSlashCommand())
            .Register(new ExitSlashCommand())
            .Register(new ClearSlashCommand())
            .Register(new HistorySlashCommand())
            .Register(new CopySlashCommand(platform is null ? null : platform.CopyToClipboard))
            .Register(new AddSlashCommand());

        if (modelType == ModelType.Multimodal)
        {
            router.Register(new ImageSlashCommand());
        }

        router
            .Register(new ContextSlashCommand())
            .Register(new SystemSlashCommand())
            .Register(new TemperatureSlashCommand())
            .Register(new MaxTokensSlashCommand());

        if (voice is not null)
        {
            router.Register(new VoiceSlashCommand(voice));
        }

        return router;
    }
}
