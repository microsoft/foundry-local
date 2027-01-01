// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using Foundry.Cli.Commands.Models;
using Foundry.Cli.Commands.Transcribe.Input;
using Foundry.Cli.Commands.Transcribe.Slash;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Platform;
using Foundry.Core.Platform.Audio;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

namespace Foundry.Cli.Commands.Transcribe;

/// <summary>
/// Builds the top-level <c>foundry transcribe</c> command. Mirrors
/// <see cref="Foundry.Cli.Commands.Chat.ChatCommandTree"/>: resolve the
/// model, ensure it's downloaded + loaded, then enter an interactive
/// session — but instead of the chat REPL the session is the
/// <see cref="TranscribeSession"/> recording loop.
/// </summary>
internal static class TranscribeCommandTree
{
    private static readonly Option<string?> FileOption = new("--file", "-f")
    {
        Description = "Transcribe a local audio file in one shot and exit (non-interactive). Required for use with --output json.",
        HelpName = "path",
    };

    internal static bool IsInteractiveInvocation(ParseResult parseResult)
    {
        ArgumentNullException.ThrowIfNull(parseResult);
        return string.IsNullOrWhiteSpace(parseResult.GetValue(FileOption));
    }

    internal static Command Build(Func<OutputMode, ServiceProvider> serviceFactory)
    {
        ArgumentNullException.ThrowIfNull(serviceFactory);

        var command = new Command("transcribe", "Start an interactive local speech transcription session or transcribe a file");

        var modelOption = new Option<string?>("--model", "-m")
        {
            Description = "Speech model alias, variant id, or model id. Omit to choose from an interactive picker.",
            HelpName = "model",
        };

        var languageOption = new Option<string?>("--language", "-l")
        {
            Description = "Optional language hint, for example \"en\". Defaults to the model setting.",
            HelpName = "code",
        };

        command.Add(modelOption);
        command.Add(languageOption);
        command.Add(FileOption);

        command.SetAction((parseResult, ct) => RunAsync(
            parseResult, serviceFactory, modelOption, languageOption, FileOption, ct));

        return command;
    }

    private static async Task<int> RunAsync(
        ParseResult parseResult,
        Func<OutputMode, ServiceProvider> serviceFactory,
        Option<string?> modelOption,
        Option<string?> languageOption,
        Option<string?> fileOption,
        CancellationToken cancellationToken)
    {
        var outputMode = parseResult.GetValue(Program.OutputOption);
        var requested = parseResult.GetValue(modelOption);
        var language = parseResult.GetValue(languageOption);
        var file = parseResult.GetValue(fileOption);

        // Interactive mode does not support --output json — there is no
        // single response to emit. File mode (--file) DOES support json
        // (it emits one TranscribeCommandResponse and exits). Mirror the
        // chat / complete split: interactive rejects with exit 2, file
        // mode emits the JSON DTO.
        if (outputMode == OutputMode.Json && string.IsNullOrWhiteSpace(file))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "'foundry transcribe' is interactive and does not support --output json without --file.",
                hint: "Pass --file <path> to transcribe a file non-interactively, or run without --output json.");
        }

        if (!string.IsNullOrWhiteSpace(file) && string.IsNullOrWhiteSpace(requested))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                "'foundry transcribe --file' requires --model.",
                hint: "Pass --model <model> to keep file transcription non-interactive.");
        }

        await using var sp = serviceFactory(outputMode);
        var catalog = sp.GetRequiredService<IModelCatalogService>();
        var prompts = sp.GetRequiredService<IPromptService>();

        using var consoleCancellation = string.IsNullOrWhiteSpace(file)
            ? new Foundry.Cli.Commands.Chat.InteractiveConsoleCancellationScope(cancellationToken)
            : null;
        var interactiveCancellationToken = consoleCancellation?.Token ?? cancellationToken;

        if (string.IsNullOrWhiteSpace(requested))
        {
            // Reuse ModelCommandTree.PickVariantAsync with a speech-only
            // filter so the picker UX (status glyph + aligned columns)
            // matches the chat picker exactly.
            requested = await ModelCommandTree.PickVariantAsync(
                catalog, prompts, "Select a speech model to transcribe with:", interactiveCancellationToken,
                filter: v => v.Type == ModelType.Speech).ConfigureAwait(false);
        }

        var detail = await ModelResolution.ResolveOrSuggestAsync(
            catalog, prompts, outputMode, requested, interactiveCancellationToken).ConfigureAwait(false);

        NonSpeechModelGuard.GuardTranscribeTarget(detail);

        if (!string.IsNullOrWhiteSpace(file))
        {
            return await RunNonInteractiveFileAsync(
                sp, detail, language, file, outputMode, cancellationToken).ConfigureAwait(false);
        }

        return await RunTranscribeSessionAsync(
            sp,
            detail,
            language,
            consoleCancellation!.RegisterActiveOperation,
            interactiveCancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Post-resolution transcribe session entry. Encapsulates
    /// ensure-cached-and-loaded plus the recording session loop so that
    /// <c>foundry transcribe</c> and the speech branch of <c>foundry run</c>
    /// share one implementation.
    /// </summary>
    /// <remarks>
    /// Caller is responsible for resolving <paramref name="detail"/> and for
    /// guarding against non-speech models (the public <c>transcribe</c>
    /// command does this via <see cref="NonSpeechModelGuard"/>; <c>run</c>
    /// only invokes this branch when it has already detected a speech model).
    /// </remarks>
    internal static async Task<int> RunTranscribeSessionAsync(
        ServiceProvider sp,
        ModelDetail detail,
        string? language,
        Func<CancellationTokenSource, IDisposable>? registerPerTurnCancellation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sp);
        ArgumentNullException.ThrowIfNull(detail);

        var catalog = sp.GetRequiredService<IModelCatalogService>();
        var prompts = sp.GetRequiredService<IPromptService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();
        var audio = sp.GetRequiredService<IAudioService>();
        var mic = sp.GetRequiredService<IMicrophoneCapture>();

        await Foundry.Cli.Commands.Models.ModelPreparation
            .EnsureCachedAndLoadedAsync(sp, catalog, detail, cancellationToken).ConfigureAwait(false);

        // Resolve live-vs-file capability once per session, AFTER the
        // model is loaded (the probe opens a live session to detect
        // support, which requires the model to be loaded first). The
        // result is shared between the router (gates /add) and the
        // session loop (picks live vs file-mode pipeline).
        var liveSupported = await ProbeLiveSupportAsync(audio, detail.Id, cancellationToken).ConfigureAwait(false);

        var ansiConsole = sp.GetService<IAnsiConsole>() ?? Output.AnsiConsoleFactory.Create();
        var transcribeRenderer = sp.GetService<ITranscribeRenderer>() ?? new SpectreTranscribeRenderer(ansiConsole);
        await using var keyReader = sp.GetService<IKeyEventReader>() ?? CreateKeyReader();

        renderer.RenderActionHeader("Transcribing", detail.Alias, language);
        // First-time discovery hint: surface slash commands once at session
        // start (mirrors the chat session banner). Kept terse so we don't
        // bury the modality-specific recording instructions the session
        // controller renders next.
        renderer.RenderInfo("Type /help to see transcribe commands, /exit to quit.");

        // Wire post-processing services for /summarize, /ask, and /copy.
        // ChatService + IPlatformService are optional in minimal test
        // containers — degrade gracefully (the slash commands surface a
        // friendly error when invoked without these wired).
        var chatService = sp.GetService<IChatService>();
        var platform = sp.GetService<IPlatformService>();
        TranscribePostProcessServices? postProcess = chatService is null
            ? null
            : new TranscribePostProcessServices(
                catalog,
                prompts,
                chatService,
                ansiConsole,
                (model, ct) => Foundry.Cli.Commands.Models.ModelPreparation
                    .EnsureCachedAndLoadedAsync(sp, catalog, model, ct),
                registerPerTurnCancellation);

        var router = BuildSlashCommandRouter(
            postProcess is not null, platform, micSupported: mic.IsSupported, liveSupported: liveSupported);
        var controller = new RecordingController();
        var context = new TranscribeSessionContext(
            detail, audio, transcribeRenderer, renderer, router, controller, language, postProcess,
            micSupported: mic.IsSupported, liveSupported: liveSupported);

        var session = new TranscribeSession(context, keyReader, mic);
        await session.RunAsync(cancellationToken).ConfigureAwait(false);

        renderer.RenderInfo("Transcription session ended.");
        return 0;
    }

    /// <summary>
    /// Non-interactive entry point for <c>foundry transcribe --file</c>.
    /// Probes live-support so live-only models (which cannot transcribe
    /// files) get a typed error instead of an opaque SDK failure, then
    /// calls <see cref="IAudioService.TranscribeFileAsync"/> and renders
    /// the aggregated transcript.
    /// </summary>
    internal static async Task<int> RunNonInteractiveFileAsync(
        ServiceProvider sp,
        ModelDetail detail,
        string? language,
        string filePath,
        OutputMode outputMode,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sp);
        ArgumentNullException.ThrowIfNull(detail);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var catalog = sp.GetRequiredService<IModelCatalogService>();
        var audio = sp.GetRequiredService<IAudioService>();
        var renderer = sp.GetRequiredService<IOutputRenderer>();
        var ansiConsole = sp.GetService<IAnsiConsole>() ?? Output.AnsiConsoleFactory.Create();

        // Strip surrounding quotes — paste-from-Explorer paths often arrive
        // double-quoted on Windows. Mirrors AddSlashCommand's normalization.
        var trimmed = filePath.Trim().Trim('"');
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Invalid file path: {trimmed}",
                innerException: ex);
        }

        if (!File.Exists(fullPath))
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"File not found: {fullPath}");
        }

        await Foundry.Cli.Commands.Models.ModelPreparation
            .EnsureCachedAndLoadedAsync(sp, catalog, detail, cancellationToken).ConfigureAwait(false);

        var liveSupported = await ProbeLiveSupportAsync(audio, detail.Id, cancellationToken).ConfigureAwait(false);
        if (liveSupported)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Model '{detail.Alias}' only supports live-streaming transcription; it cannot transcribe an audio file.",
                hint: "Omit --file to record from the microphone, or pick a speech model that supports offline (file-based) transcription.");
        }

        var result = await audio.TranscribeFileAsync(
            detail.Id, fullPath, language, cancellationToken).ConfigureAwait(false);

        if (outputMode == OutputMode.Json)
        {
            renderer.RenderJson(
                new TranscribeCommandResponse(
                    Model: detail.Id,
                    File: fullPath,
                    Text: result.Text ?? string.Empty,
                    Language: result.Language,
                    DurationSeconds: result.DurationSeconds),
                TranscribeCommandJsonContext.Default.TranscribeCommandResponse);
            return 0;
        }

        // Plain transcript on stdout — pipeable to other tools without
        // status icons or markup leaking in.
        ansiConsole.WriteLine(result.Text ?? string.Empty);
        return 0;
    }

    /// <summary>
    /// Probes <see cref="IAudioService.IsLiveSupportedAsync"/>, mapping
    /// transport / SDK failures to a typed <see cref="FoundryException"/>
    /// with a hint. Kept private so the same wrapper is used by both
    /// interactive and non-interactive entry points.
    /// </summary>
    private static async Task<bool> ProbeLiveSupportAsync(
        IAudioService audio, string modelId, CancellationToken cancellationToken)
    {
        try
        {
            return await audio.IsLiveSupportedAsync(modelId, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (FoundryException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new FoundryException(
                ErrorCode.InvalidArgument,
                $"Failed to determine transcription mode for model '{modelId}': {ex.Message}",
                hint: "This model may not support transcription. Try 'foundry model load <other-model>' and re-run.",
                innerException: ex);
        }
    }

    /// <summary>
    /// Builds the slash-command registry shared by every transcribe session.
    /// Order here is the order <c>/help</c> displays. Post-processing
    /// commands (<c>/summarize</c>, <c>/ask</c>) are only registered when
    /// <paramref name="postProcessAvailable"/> is true so minimal test
    /// containers don't see a command they can't satisfy. The mic-bound
    /// <c>/record</c> + <c>/stop</c> pair is only registered when
    /// <paramref name="micSupported"/> is true so the user never sees a
    /// command they can't run on this build. <c>/add</c> (file-mode
    /// transcription) is hidden when <paramref name="liveSupported"/> is
    /// true because live-streaming-only models cannot transcribe files.
    /// </summary>
    internal static TranscribeSlashCommandRouter BuildSlashCommandRouter(
        bool postProcessAvailable = false,
        IPlatformService? platform = null,
        bool micSupported = true,
        bool liveSupported = false)
    {
        var router = new TranscribeSlashCommandRouter()
            .Register(new HelpSlashCommand())
            .Register(new ExitSlashCommand())
            .Register(new ClearSlashCommand());

        if (!liveSupported)
        {
            router.Register(new AddSlashCommand());
        }

        if (micSupported)
        {
            router
                .Register(new RecordSlashCommand())
                .Register(new StopSlashCommand());
        }

        if (postProcessAvailable)
        {
            router
                .Register(new SummarizeSlashCommand())
                .Register(new AskSlashCommand());
        }

        // /copy is useful even without post-processing — it falls back to
        // the most recent transcript. Always register it (gated only on
        // clipboard availability for the actual write).
        router.Register(new CopySlashCommand(platform is null ? null : platform.CopyToClipboard));

        return router;
    }

    internal static IKeyEventReader CreateKeyReader()
    {
        if (OperatingSystem.IsWindows())
        {
            var raw = WindowsRawConsoleKeyEventReader.TryCreate();
            if (raw is not null)
            {
                return raw;
            }
        }
        else if (OperatingSystem.IsMacOS() && !Console.IsInputRedirected)
        {
            // macOS terminals have no native key-up event; the autorepeat
            // reader synthesizes SpaceUp from OS key-repeat silence so
            // press-and-hold recording works the same as on Windows.
            return new AutorepeatKeyEventReader();
        }
        return new ConsoleReadKeyEventReader();
    }
}
