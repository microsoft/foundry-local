// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Output;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Spectre.Console;

namespace Foundry.Cli.Commands.Transcribe.Slash;

/// <summary>
/// Mutable per-session state and shared services made available to every
/// transcribe slash command. Created once per <c>foundry transcribe</c>
/// invocation, never shared across sessions.
/// </summary>
public sealed class TranscribeSessionContext
{
    public TranscribeSessionContext(
        ModelDetail model,
        IAudioService audioService,
        ITranscribeRenderer renderer,
        IOutputRenderer statusRenderer,
        TranscribeSlashCommandRouter slashCommands,
        RecordingController controller,
        string? language = null,
        TranscribePostProcessServices? postProcess = null,
        bool micSupported = true,
        bool liveSupported = false)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(audioService);
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(statusRenderer);
        ArgumentNullException.ThrowIfNull(slashCommands);
        ArgumentNullException.ThrowIfNull(controller);

        Model = model;
        AudioService = audioService;
        Renderer = renderer;
        StatusRenderer = statusRenderer;
        SlashCommands = slashCommands;
        Controller = controller;
        Language = language;
        PostProcess = postProcess;
        MicSupported = micSupported;
        LiveSupported = liveSupported;
    }

    /// <summary>Resolved speech model bound to this session.</summary>
    public ModelDetail Model { get; }

    /// <summary>Audio service for both file streaming and live sessions.</summary>
    public IAudioService AudioService { get; }

    /// <summary>Transcript and recording-status sink (Spectre-backed in production).</summary>
    public ITranscribeRenderer Renderer { get; }

    /// <summary>Status / informational sink — used for slash command errors and notes.</summary>
    public IOutputRenderer StatusRenderer { get; }

    /// <summary>Slash command registry; exposed so <c>/help</c> can enumerate it.</summary>
    public TranscribeSlashCommandRouter SlashCommands { get; }

    /// <summary>Recording state machine — slash commands toggle it the same way Space does.</summary>
    public RecordingController Controller { get; }

    /// <summary>Whether live microphone recording commands are available in this session.</summary>
    public bool MicSupported { get; }

    /// <summary>
    /// Whether the bound model supports live (streaming) PCM transcription.
    /// Resolved once in <c>TranscribeCommandTree.RunTranscribeSessionAsync</c>
    /// via <see cref="IAudioService.IsLiveSupportedAsync"/>; reused by the
    /// session loop (live vs file-mode recording pipeline) and by slash
    /// command gating (file-only commands such as <c>/add</c> are hidden
    /// when <see langword="true"/>).
    /// </summary>
    public bool LiveSupported { get; }

    /// <summary>Optional language hint (ISO-639). <see langword="null"/> lets the model auto-detect.</summary>
    public string? Language { get; }

    /// <summary>
    /// Most recent finalized transcript (post-stop or <c>/add</c>), read
    /// through the renderer so it stays in lockstep with what the user
    /// last saw on screen. <see langword="null"/> until a recording or
    /// <c>/add</c> has produced text.
    /// </summary>
    public string? LastFinalTranscript => Renderer.LastFinalTranscript;

    /// <summary>
    /// Most recent post-processing chat output (<c>/summarize</c> or
    /// <c>/ask</c>). <c>/copy</c> prefers this over
    /// <see cref="LastFinalTranscript"/> only while it still belongs to the
    /// current transcript; a new recording or <c>/clear</c> invalidates it.
    /// </summary>
    public string? LastModelOutput { get; private set; }

    /// <summary>
    /// Transcript snapshot that produced <see cref="LastModelOutput"/>.
    /// Used to avoid copying a stale summary after the user records a new
    /// utterance or clears the transcript.
    /// </summary>
    public string? LastModelOutputSourceTranscript { get; private set; }

    /// <summary>
    /// Chat model picked on the first <c>/summarize</c> or <c>/ask</c>
    /// invocation and reused for every subsequent invocation in this
    /// session. <see langword="null"/> until the user picks one.
    /// </summary>
    public ModelDetail? PostProcessChatModel { get; set; }

    /// <summary>
    /// Services required to drive the post-processing slash commands.
    /// <see langword="null"/> in minimal test contexts where those
    /// commands are not registered; the commands surface a friendly error
    /// when invoked without these wired.
    /// </summary>
    public TranscribePostProcessServices? PostProcess { get; }

    /// <summary>Stores the latest post-processing output and its transcript source.</summary>
    public void SetLastModelOutput(string output, string sourceTranscript)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(output);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceTranscript);
        LastModelOutput = output;
        LastModelOutputSourceTranscript = sourceTranscript;
    }

    /// <summary>Clears stale post-processing output, e.g. after <c>/clear</c>.</summary>
    public void ClearLastModelOutput()
    {
        LastModelOutput = null;
        LastModelOutputSourceTranscript = null;
    }
}

/// <summary>
/// Bundle of services the post-processing slash commands
/// (<c>/summarize</c>, <c>/ask</c>) need: catalog + prompt for the lazy
/// chat-model picker, chat service for opening sessions, the AnsiConsole
/// for streaming, and a delegate that downloads-and-loads the picked
/// model (factored out so tests don't need a real ServiceProvider).
/// </summary>
public sealed class TranscribePostProcessServices
{
    public TranscribePostProcessServices(
        IModelCatalogService catalog,
        IPromptService prompts,
        IChatService chatService,
        IAnsiConsole ansiConsole,
        Func<ModelDetail, CancellationToken, Task> ensureModelLoadedAsync,
        Func<CancellationTokenSource, IDisposable>? registerPerTurnCancellation = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentNullException.ThrowIfNull(chatService);
        ArgumentNullException.ThrowIfNull(ansiConsole);
        ArgumentNullException.ThrowIfNull(ensureModelLoadedAsync);

        Catalog = catalog;
        Prompts = prompts;
        ChatService = chatService;
        AnsiConsole = ansiConsole;
        EnsureModelLoadedAsync = ensureModelLoadedAsync;
        RegisterPerTurnCancellation = registerPerTurnCancellation ?? RegisterConsoleCancelHandler;
    }

    public IModelCatalogService Catalog { get; }
    public IPromptService Prompts { get; }
    public IChatService ChatService { get; }
    public IAnsiConsole AnsiConsole { get; }

    /// <summary>
    /// Downloads (when missing) and loads the picked chat model. Wired by
    /// the production factory to <c>ModelPreparation.EnsureCachedAndLoadedAsync</c>
    /// so the download-progress widget matches `foundry chat`.
    /// </summary>
    public Func<ModelDetail, CancellationToken, Task> EnsureModelLoadedAsync { get; }

    /// <summary>
    /// Registers Ctrl+C handling for one post-processing turn. Production
    /// cancels only the per-turn CTS; tests can inject a no-op or capture
    /// the CTS without touching the process-wide console event.
    /// </summary>
    public Func<CancellationTokenSource, IDisposable> RegisterPerTurnCancellation { get; }

    private static IDisposable RegisterConsoleCancelHandler(CancellationTokenSource perTurnCts)
    {
        ArgumentNullException.ThrowIfNull(perTurnCts);
        ConsoleCancelEventHandler handler = (_, e) =>
        {
            e.Cancel = true;
            if (!perTurnCts.IsCancellationRequested)
            {
                perTurnCts.Cancel();
            }
        };

        Console.CancelKeyPress += handler;
        return new DelegateDisposable(() => Console.CancelKeyPress -= handler);
    }

    private sealed class DelegateDisposable : IDisposable
    {
        private readonly Action _dispose;
        private bool _disposed;

        public DelegateDisposable(Action dispose)
        {
            ArgumentNullException.ThrowIfNull(dispose);
            _dispose = dispose;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _dispose();
        }
    }
}
