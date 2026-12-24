// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json.Serialization.Metadata;
using Foundry.Cli;
using Foundry.Cli.Commands.Chat.Input;
using Foundry.Cli.Commands.Transcribe;
using Foundry.Cli.Commands.Transcribe.Input;
using Foundry.Cli.Prompts;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Platform.Audio;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32.SafeHandles;
using Spectre.Console;

if (!OperatingSystem.IsWindows())
{
    return 2;
}

if (!NativeConsole.AllocConsole() &&
    Marshal.GetLastPInvokeError() != NativeConsole.ErrorAccessDenied)
{
    Console.Error.WriteLine($"AllocConsole failed: {Marshal.GetLastPInvokeError()}");
    return 3;
}

var mode = args.SingleOrDefault() switch
{
    "active" => HostMode.ActiveChat,
    "run-chat" => HostMode.RunChat,
    "run-speech" => HostMode.RunSpeech,
    "transcribe" => HostMode.TranscribeStandalone,
    "idle" => HostMode.IdleChat,
    "line-redirected" => HostMode.RedirectedChat,
    "run-line-redirected" => HostMode.RedirectedRun,
    "line-non-ansi" => HostMode.NonAnsiChat,
    "picker" => HostMode.Picker,
    "transcribe-key-fallback" => HostMode.TranscribeKeyFallback,
    "transcribe-key-raw" => HostMode.TranscribeRawKey,
    "noninteractive" => HostMode.NonInteractive,
    "noninteractive-file" => HostMode.NonInteractiveFile,
    _ => throw new ArgumentException("Unknown console-control host mode."),
};

var attachedInput = mode is HostMode.NonAnsiChat or HostMode.Picker or HostMode.TranscribeKeyFallback or HostMode.TranscribeRawKey
    ? NativeConsole.CreateFile("CONIN$", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero)
    : null;
if (attachedInput is not null &&
    (attachedInput.IsInvalid || !NativeConsole.SetStdHandle(-10, attachedInput)))
{
    throw new InvalidOperationException($"Attaching console stdin failed: {Marshal.GetLastPInvokeError()}");
}

var state = new HostState(mode);
var renderer = new HostRenderer();

ServiceProvider BuildServices(OutputMode outputMode)
{
    if (outputMode != OutputMode.Text)
    {
        throw new InvalidOperationException("The console-control host only supports text output.");
    }

    var services = new ServiceCollection();
    services.AddSingleton<IModelCatalogService>(new HostCatalog(state));
    services.AddSingleton<IChatService>(new HostChatService(state));
    services.AddSingleton<IResponsesService>(new UnexpectedResponsesService());
    services.AddSingleton<IAudioService>(new HostAudioService(state));
    services.AddSingleton<IMicrophoneCapture>(new UnsupportedMicrophoneCapture());
    services.AddSingleton<IModelDownloadProgressReporter>(new NoOpDownloadReporter());
    services.AddSingleton<IOutputRenderer>(renderer);
    var ansiConsole = AnsiConsole.Create(new AnsiConsoleSettings
    {
        Ansi = mode == HostMode.NonAnsiChat ? AnsiSupport.No : AnsiSupport.Yes,
        Interactive = InteractionSupport.Yes,
        ColorSystem = ColorSystemSupport.NoColors,
        Out = new AnsiConsoleOutput(Console.Out),
        Enrichment = new() { UseDefaultEnrichers = false },
    });
    services.AddSingleton<IPromptService>(mode switch
    {
        HostMode.TranscribeStandalone => new HostChatModelPromptService(),
        HostMode.Picker => new CancellationPickerPromptService(state, ansiConsole),
        _ => new UnexpectedPromptService(),
    });
    services.AddSingleton<IChatInputReader>(
        mode is HostMode.RedirectedChat or HostMode.RedirectedRun or HostMode.NonAnsiChat
            ? new SpectreChatInputReader(ansiConsole, new BlockingLineInputDriver(state))
            : new ConsoleLineInputReader(state, ansiConsole));
    if (mode == HostMode.RunSpeech)
    {
        services.AddSingleton<IKeyEventReader>(new ConsoleCancellationKeyReader(state));
    }
    else if (mode is HostMode.TranscribeKeyFallback or HostMode.TranscribeRawKey)
    {
        services.AddSingleton<IKeyEventReader>(new CancellationFallbackKeyReader(state));
    }
    else if (mode == HostMode.TranscribeStandalone)
    {
        // The real transcribe session loop reads keys from this reader; it types
        // `/summarize` to start a post-processing turn, waits for that turn to be
        // cancelled, then types `/exit`. The transcript is served by
        // HostTranscribeRenderer so /summarize has input without a live recording.
        services.AddSingleton<IKeyEventReader>(new ScriptedTranscribeKeyReader(state));
        services.AddSingleton<ITranscribeRenderer>(new HostTranscribeRenderer());
    }
    services.AddSingleton<IAnsiConsole>(ansiConsole);
    return services.BuildServiceProvider();
}

var commandArguments = mode switch
{
    HostMode.ActiveChat => new[] { "chat", HostCatalog.ModelId },
    HostMode.RunChat => new[] { "run", HostCatalog.ModelId },
    HostMode.RunSpeech => new[] { "run", HostCatalog.ModelId },
    HostMode.TranscribeStandalone => new[] { "transcribe", "-m", HostCatalog.ModelId },
    HostMode.IdleChat => new[] { "chat", HostCatalog.ModelId },
    HostMode.RedirectedChat or HostMode.NonAnsiChat => new[] { "chat", HostCatalog.ModelId },
    HostMode.RedirectedRun => new[] { "run", HostCatalog.ModelId },
    HostMode.Picker => new[] { "chat" },
    HostMode.TranscribeKeyFallback or HostMode.TranscribeRawKey => new[] { "transcribe", "-m", HostCatalog.ModelId },
    HostMode.NonInteractive => new[] { "complete", HostCatalog.ModelId, "WAIT_FOR_CTRL_C", "--stream" },
    HostMode.NonInteractiveFile => new[]
    {
        "transcribe", "-m", HostCatalog.ModelId, "--file", typeof(HostState).Assembly.Location,
    },
    _ => throw new InvalidOperationException($"Unsupported host mode: {mode}."),
};

var exitCode = await Foundry.Cli.Program.InvokeAsync(
    commandArguments,
    Console.Error,
    Foundry.Cli.Program.BuildRootCommand(BuildServices));

Console.WriteLine($"PROGRAM_EXIT:{exitCode}");
Console.WriteLine($"CTRL_C_EVENTS:{state.CtrlCEvents}");
Console.WriteLine($"IDLE_CTRL_C_KEYS:{state.IdleCtrlCKeys}");
Console.WriteLine($"GENERATION_CALLS:{state.GenerationCalls}");
for (var index = 0; index < state.LastUserPromptByCall.Count; index++)
{
    Console.WriteLine($"GENERATION_PROMPT:{index + 1}:{state.LastUserPromptByCall[index]}");
}

if (mode is HostMode.ActiveChat or HostMode.RunChat)
{
    Console.WriteLine($"CANCELLED_MESSAGES:{renderer.Infos.Count(info => info == "Response cancelled.")}");
}

// Like the inherited standard handles, attached stdin belongs to the process.
// Closing it while ReadLine is pending would itself wait for another keystroke.
GC.KeepAlive(attachedInput);
return exitCode;

internal enum HostMode
{
    ActiveChat,
    RunChat,
    RunSpeech,
    TranscribeStandalone,
    IdleChat,
    RedirectedChat,
    RedirectedRun,
    NonAnsiChat,
    Picker,
    TranscribeKeyFallback,
    TranscribeRawKey,
    NonInteractive,
    NonInteractiveFile,
}

internal sealed class BlockingLineInputDriver : IConsoleInputDriver
{
    private readonly HostState _state;

    public BlockingLineInputDriver(HostState state) => _state = state;

    public bool IsInputRedirected => SystemConsoleInputDriver.Instance.IsInputRedirected;

    public string? ReadLine()
    {
        if (IsInputRedirected == (_state.Mode == HostMode.NonAnsiChat))
        {
            throw new InvalidOperationException("The line-input host has the wrong stdin attachment.");
        }

        Console.WriteLine("LINE_INPUT_WAITING");
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            _state.SendSingleCtrlCEvent();
        }, CancellationToken.None);
        return SystemConsoleInputDriver.Instance.ReadLine();
    }

    public ConsoleKeyInfo ReadKey() => throw new InvalidOperationException("Expected the line-input fallback.");
    public string? ReadClipboardText() => throw new InvalidOperationException("Expected the line-input fallback.");
    public ConsoleInputGeometry? GetConsoleGeometry() => throw new InvalidOperationException("Expected the line-input fallback.");
    public ConsoleInputGeometry? SetCursorPosition(int left, int top) => throw new InvalidOperationException("Expected the line-input fallback.");
    public ConsoleInputGeometry? ReserveRows(int rows) => throw new InvalidOperationException("Expected the line-input fallback.");
}

internal sealed class CancellationPickerPromptService : IPromptService
{
    private readonly HostState _state;
    private readonly SpectrePromptService _prompts;

    public CancellationPickerPromptService(HostState state, IAnsiConsole console)
    {
        _state = state;
        _prompts = new SpectrePromptService(console);
    }

    public Task<T> SelectAsync<T>(
        string title, IEnumerable<T> choices, CancellationToken cancellationToken = default)
        where T : notnull
    {
        Console.WriteLine("PICKER_WAITING");
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            _state.SendSingleCtrlCEvent();
        }, CancellationToken.None);
        return _prompts.SelectAsync(title, choices, cancellationToken);
    }

    public Task<bool> ConfirmAsync(string question, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Expected the model picker.");

    public Task<string> TextInputAsync(
        string prompt, string? placeholder = null, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Expected the model picker.");
}

internal sealed class HostState
{
    private int _ctrlCEvents;
    private int _idleCtrlCKeys;
    private int _generationCalls;

    public HostState(HostMode mode) => Mode = mode;

    public HostMode Mode { get; }
    public int CtrlCEvents => Volatile.Read(ref _ctrlCEvents);
    public int IdleCtrlCKeys => Volatile.Read(ref _idleCtrlCKeys);
    public int GenerationCalls => Volatile.Read(ref _generationCalls);
    public List<string> LastUserPromptByCall { get; } = [];

    public int RecordGeneration(IReadOnlyList<ChatMessage> messages)
    {
        var call = Interlocked.Increment(ref _generationCalls);
        var lastUserPrompt = messages.Last(message => message.Role == ChatRole.User).Content;
        LastUserPromptByCall.Add(lastUserPrompt);
        Console.WriteLine($"GENERATION_STARTED:{call}:{lastUserPrompt}");
        return call;
    }

    public void SendSingleCtrlCEvent(bool announce = true)
    {
        var count = Interlocked.Increment(ref _ctrlCEvents);
        if (count != 1)
        {
            throw new InvalidOperationException($"Attempted to send CTRL_C_EVENT {count} times.");
        }

        if (announce)
        {
            Console.WriteLine("CTRL_C_EVENT_SENT");
        }

        if (!NativeConsole.GenerateConsoleCtrlEvent(NativeConsole.CtrlCEvent, 0))
        {
            throw new InvalidOperationException(
                $"GenerateConsoleCtrlEvent failed: {Marshal.GetLastPInvokeError()}");
        }
    }

    public void RecordIdleCtrlCKey() => Interlocked.Increment(ref _idleCtrlCKeys);
}

internal sealed class ConsoleLineInputReader : IChatInputReader
{
    private readonly HostState _state;
    private readonly SpectreChatInputReader _idleInput;
    private int _prompt;

    public ConsoleLineInputReader(HostState state, IAnsiConsole console)
    {
        _state = state;
        _idleInput = new SpectreChatInputReader(console, new IdleCtrlCInputDriver(state));
    }

    public Task<string?> ReadAsync(CancellationToken cancellationToken = default)
    {
        var prompt = Interlocked.Increment(ref _prompt);
        Console.WriteLine($"PROMPT_READY:{prompt}");

        if (_state.Mode is HostMode.ActiveChat or HostMode.RunChat && prompt == 3)
        {
            return _idleInput.ReadAsync(cancellationToken);
        }

        if (_state.Mode == HostMode.IdleChat && prompt == 1)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
                _state.SendSingleCtrlCEvent();
            }, CancellationToken.None);

            return WaitForCancellationAsync(cancellationToken);
        }

        return Console.In.ReadLineAsync(cancellationToken).AsTask();
    }

    private static async Task<string?> WaitForCancellationAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        return null;
    }
}

internal sealed class IdleCtrlCInputDriver : IConsoleInputDriver
{
    private readonly HostState _state;
    private ConsoleInputGeometry _geometry = new(2, 0, 120, 40, 0, 0, 120, 40);

    public IdleCtrlCInputDriver(HostState state) => _state = state;

    public bool IsInputRedirected => false;

    public ConsoleKeyInfo ReadKey()
    {
        _state.RecordIdleCtrlCKey();
        return new ConsoleKeyInfo('\0', ConsoleKey.C, shift: false, alt: false, control: true);
    }

    public string? ReadLine() => throw new InvalidOperationException("Idle Ctrl+C input must use the interactive key path.");

    public string? ReadClipboardText() => throw new InvalidOperationException("Idle Ctrl+C input must not read the clipboard.");

    public ConsoleInputGeometry? GetConsoleGeometry() => _geometry;

    public ConsoleInputGeometry? SetCursorPosition(int left, int top)
    {
        _geometry = _geometry with { CursorLeft = left, CursorTop = top };
        return _geometry;
    }

    public ConsoleInputGeometry? ReserveRows(int rows) =>
        throw new InvalidOperationException("Idle Ctrl+C input must not scroll the console.");
}

internal sealed class CancellationFallbackKeyReader : IKeyEventReader
{
    private readonly HostState _state;
    private readonly IKeyEventReader _reader;

    public CancellationFallbackKeyReader(HostState state)
    {
        _state = state;
        _reader = state.Mode == HostMode.TranscribeRawKey && OperatingSystem.IsWindows()
            ? WindowsRawConsoleKeyEventReader.TryCreate()
                ?? throw new InvalidOperationException("Unable to create the raw console key reader.")
            : new ConsoleReadKeyEventReader();
    }

    public bool SupportsKeyUp => _reader.SupportsKeyUp;

    public Task<TranscribeKey> ReadAsync(CancellationToken cancellationToken)
    {
        Console.WriteLine("TRANSCRIBE_KEY_FALLBACK_WAITING");
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
            _state.SendSingleCtrlCEvent();
        }, CancellationToken.None);
        return _reader.ReadAsync(cancellationToken);
    }

    public ValueTask DisposeAsync() => _reader.DisposeAsync();
}

internal sealed class ConsoleCancellationKeyReader : IKeyEventReader
{
    private readonly HostState _state;
    private int _reads;

    public ConsoleCancellationKeyReader(HostState state) => _state = state;

    public bool SupportsKeyUp => false;

    public Task<TranscribeKey> ReadAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Increment(ref _reads) != 1)
        {
            throw new InvalidOperationException("Speech host unexpectedly requested another key.");
        }

        Console.WriteLine("TRANSCRIBE_INPUT_READY");
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
            _state.SendSingleCtrlCEvent();
        }, CancellationToken.None);

        return WaitForCancellationAsync(cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        Console.WriteLine("TRANSCRIBE_INPUT_DISPOSED");
        return ValueTask.CompletedTask;
    }

    private static async Task<TranscribeKey> WaitForCancellationAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
        return TranscribeKey.Eof;
    }
}

internal sealed class HostChatService : IChatService
{
    private readonly HostState _state;

    public HostChatService(HostState state) => _state = state;

    public Task<IChatSession> CreateSessionAsync(
        string aliasOrId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IChatSession>(new HostChatSession(_state));
}

internal sealed class HostChatSession : IChatSession
{
    private readonly HostState _state;

    public HostChatSession(HostState state) => _state = state;

    public async IAsyncEnumerable<ChatResponse> StreamCompletionAsync(
        IReadOnlyList<ChatMessage> messages,
        ChatCompletionOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        var call = _state.RecordGeneration(messages);
        if (_state.Mode == HostMode.NonInteractive)
        {
            Console.WriteLine("NONINTERACTIVE_OPERATION_WAITING");
            _state.SendSingleCtrlCEvent();

            // Ignore command cancellation to verify that one-shot invocation
            // cancellation still exits within its normal bounded timeout.
            await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None).ConfigureAwait(false);
            yield break;
        }

        if (_state.Mode == HostMode.TranscribeStandalone)
        {
            // This is the transcribe `/summarize` post-processing turn. Stream a
            // chunk, fire a single CTRL_C_EVENT, then block on the per-turn token.
            // With single-owner cancellation the scope cancels only this turn, the
            // transcribe session returns to its prompt, and the process must stay
            // alive past System.CommandLine's former 5s ProcessTerminationTimeout.
            yield return new ChatResponse { ContentDelta = "summary-in-progress" };
            Console.WriteLine();
            Console.WriteLine("SUMMARIZE_STREAM_CHUNK_OBSERVED");
            _state.SendSingleCtrlCEvent();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            yield break;
        }

        if (call == 1)
        {
            yield return new ChatResponse { ContentDelta = "partial response that must not commit" };
            _state.SendSingleCtrlCEvent(announce: false);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            yield break;
        }

        if (call != 2)
        {
            throw new InvalidOperationException($"Unexpected generation call {call}; a turn was replayed.");
        }

        yield return new ChatResponse { ContentDelta = "RECOVERY_OK" };
        yield return new ChatResponse
        {
            IsTerminal = true,
            FinishReason = "stop",
            PromptTokens = 2,
            CompletionTokens = 1,
        };
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class HostCatalog : IModelCatalogService
{
    internal const string ModelId = "ctrl-c-test";
    internal const string ChatModelId = "post-process-chat";

    private readonly HostState _state;

    public HostCatalog(HostState state) => _state = state;

    private ModelDetail SpeechOrChatDetail => new()
    {
        Alias = ModelId,
        Id = ModelId,
        DisplayName = "Ctrl+C test model",
        Type = _state.Mode is HostMode.RunSpeech or HostMode.TranscribeStandalone or HostMode.TranscribeKeyFallback or HostMode.TranscribeRawKey or HostMode.NonInteractiveFile
            ? ModelType.Speech
            : ModelType.Chat,
        Device = DeviceKind.Cpu,
        Cached = true,
    };

    private static ModelDetail ChatDetail => new()
    {
        Alias = "post-process-chat",
        Id = ChatModelId,
        DisplayName = "Post-process chat model",
        Type = ModelType.Chat,
        Device = DeviceKind.Cpu,
        Cached = true,
    };

    public Task<IReadOnlyList<ModelListItem>> ListAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ModelListItem>>([]);

    public Task<IReadOnlyList<ModelVariantRow>> ListVariantsAsync(
        bool includeCachePath = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ModelVariantRow>>(
            _state.Mode is HostMode.TranscribeStandalone or HostMode.Picker
                ? [new ModelVariantRow
                    {
                        Alias = "post-process-chat",
                        VariantId = ChatModelId,
                        VariantName = ChatModelId,
                        Type = ModelType.Chat,
                        Device = DeviceKind.Cpu,
                        Cached = true,
                    }]
                : []);

    public Task<IReadOnlyList<ModelListItem>> ListCachedAsync(
        bool includeCachePath = false,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ModelListItem>>([]);

    public Task<IReadOnlyList<ModelListItem>> ListLoadedAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ModelListItem>>([]);

    public Task<ModelDetail?> GetAsync(string aliasOrId, CancellationToken cancellationToken = default) =>
        Task.FromResult<ModelDetail?>(
            string.Equals(aliasOrId, ChatModelId, StringComparison.Ordinal) ? ChatDetail : SpeechOrChatDetail);

    public Task DownloadAsync(
        string aliasOrId,
        IProgress<double>? progress = null,
        bool force = false,
        CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task LoadAsync(string aliasOrId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task UnloadAsync(string aliasOrId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task RemoveFromCacheAsync(string aliasOrId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

internal sealed class HostRenderer : IOutputRenderer
{
    public List<string> Infos { get; } = [];

    public void RenderSuccess(string message) => Console.WriteLine($"SUCCESS:{message}");
    public void RenderError(FoundryException exception) => Console.WriteLine($"ERROR:{exception.Message}");
    public void RenderWarning(string message) => Console.WriteLine($"WARNING:{message}");

    public void RenderInfo(string message)
    {
        Infos.Add(message);
        Console.WriteLine($"INFO:{message}");
    }

    public void RenderLegend(IReadOnlyList<LegendLine> lines) { }
    public void RenderActionHeader(string action, string label, string? suffix = null) =>
        Console.WriteLine($"ACTION:{action}:{label}");
    public void RenderTable<T>(IEnumerable<T> rows, IReadOnlyList<TableColumn<T>> columns) { }
    public void RenderJson<T>(T value, JsonTypeInfo<T> typeInfo) { }
    public Task RenderProgressAsync(
        string description,
        Func<IProgressReporter, CancellationToken, Task> work,
        CancellationToken cancellationToken = default) =>
        work(new NullProgressReporter(), cancellationToken);

    private sealed class NullProgressReporter : IProgressReporter
    {
        public void Report(double percent, string? status = null) { }
    }
}

internal sealed class NoOpDownloadReporter : IModelDownloadProgressReporter
{
    public Task TrackAsync(
        string label,
        long? totalBytes,
        Func<IProgress<double>, Task> download,
        CancellationToken cancellationToken = default) =>
        download(new Progress<double>());
}

internal sealed class UnexpectedResponsesService : IResponsesService
{
    public Task<IResponsesSession> CreateSessionAsync(
        string aliasOrId,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Responses should not be used by this host.");
}

internal sealed class HostAudioService : IAudioService
{
    private readonly HostState _state;

    public HostAudioService(HostState state) => _state = state;

    public async Task<TranscriptionResult> TranscribeFileAsync(
        string aliasOrId,
        string filePath,
        string? language = null,
        CancellationToken cancellationToken = default)
    {
        if (_state.Mode != HostMode.NonInteractiveFile)
        {
            throw new InvalidOperationException("Audio should not be used by this host.");
        }

        Console.WriteLine("NONINTERACTIVE_OPERATION_WAITING");
        _state.SendSingleCtrlCEvent();
        await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None).ConfigureAwait(false);
        throw new InvalidOperationException("Bounded termination should stop the uncooperative file transcription.");
    }

    public IAsyncEnumerable<TranscriptionEvent> StreamFileAsync(
        string aliasOrId,
        string filePath,
        string? language = null,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Audio should not be used by this host.");

    public Task<IAudioLiveSession> OpenLiveSessionAsync(
        string aliasOrId,
        string? language = null,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Audio should not be used by this host.");

    public Task<bool> IsLiveSupportedAsync(
        string aliasOrId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(false);
}

internal sealed class UnexpectedPromptService : IPromptService
{
    public Task<T> SelectAsync<T>(
        string title,
        IEnumerable<T> choices,
        CancellationToken cancellationToken = default)
        where T : notnull =>
        throw new InvalidOperationException("Prompts should not be used by this host.");

    public Task<bool> ConfirmAsync(
        string question,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Prompts should not be used by this host.");

    public Task<string> TextInputAsync(
        string prompt,
        string? placeholder = null,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Prompts should not be used by this host.");
}

internal sealed class UnsupportedMicrophoneCapture : IMicrophoneCapture
{
    public bool IsSupported => false;

    public IAsyncEnumerable<ReadOnlyMemory<byte>> StartAsync(
        MicrophoneCaptureFormat format,
        int chunkMilliseconds,
        CancellationToken cancellationToken) =>
        throw new InvalidOperationException("Microphone capture should not be used by this host.");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// Prompt service for the standalone-transcribe host. The only prompt exercised
/// is the post-processing chat-model picker (first <c>/summarize</c>); the
/// catalog offers exactly one chat variant, so returning the single choice
/// resolves it without interactive input.
/// </summary>
internal sealed class HostChatModelPromptService : IPromptService
{
    public Task<T> SelectAsync<T>(
        string title,
        IEnumerable<T> choices,
        CancellationToken cancellationToken = default)
        where T : notnull =>
        Task.FromResult(choices.First());

    public Task<bool> ConfirmAsync(
        string question,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Confirm prompts should not be used by this host.");

    public Task<string> TextInputAsync(
        string prompt,
        string? placeholder = null,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Text prompts should not be used by this host.");
}

/// <summary>
/// Transcribe renderer stub that serves a canned finalized transcript so the
/// <c>/summarize</c> post-processing turn has input without a live recording.
/// Every visual member is a no-op.
/// </summary>
internal sealed class HostTranscribeRenderer : ITranscribeRenderer
{
    public string? LastFinalTranscript => "the quarterly numbers looked strong.";

    public void RenderPromptBar(bool spaceHoldSupported, bool micSupported = true) { }
    public void OnRecordingStarted() { }
    public void RenderTranscriptEvent(string text, bool isFinal) { }
    public void OnRecordingStopped() { }
    public void RenderTypedChar(char c) { }
    public void RenderBackspace() { }
    public void OnInputSubmitted() { }
    public void RenderTranscribedLine(string text) { }
    public void Clear() { }
    public void StartIndicator(TranscribeIndicator indicator) { }
    public void StopIndicator() { }
}

/// <summary>
/// Scripted key reader for the standalone-transcribe host. It first types
/// <c>/summarize</c> to start a post-processing turn (which fires the single
/// CTRL_C_EVENT). After that turn is cancelled and the session returns to its
/// prompt, it announces recovery and blocks reading stdin so the E2E can prove
/// the process outlived the former termination timeout before sending
/// <c>EXIT</c>, which types <c>/exit</c>.
/// </summary>
internal sealed class ScriptedTranscribeKeyReader : IKeyEventReader
{
    private readonly Queue<TranscribeKey> _pending = new();
    private bool _announcedPrompt;

    public ScriptedTranscribeKeyReader(HostState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        Enqueue("/summarize");
    }

    public bool SupportsKeyUp => false;

    public async Task<TranscribeKey> ReadAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();

        if (_pending.Count == 0)
        {
            if (!_announcedPrompt)
            {
                _announcedPrompt = true;
                Console.WriteLine("TRANSCRIBE_PROMPT_RECOVERED");
            }

            var line = await Console.In.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
            {
                return TranscribeKey.Eof;
            }

            Enqueue("/exit");
        }

        return _pending.Dequeue();
    }

    private void Enqueue(string command)
    {
        foreach (var c in command)
        {
            _pending.Enqueue(TranscribeKey.Char(c));
        }

        _pending.Enqueue(TranscribeKey.Enter);
    }

    public ValueTask DisposeAsync()
    {
        Console.WriteLine("TRANSCRIBE_INPUT_DISPOSED");
        return ValueTask.CompletedTask;
    }
}

internal static partial class NativeConsole
{
    internal const uint CtrlCEvent = 0;
    internal const int ErrorAccessDenied = 5;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool AllocConsole();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GenerateConsoleCtrlEvent(uint ctrlEvent, uint processGroupId);

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    internal static partial SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool SetStdHandle(int standardHandle, SafeFileHandle handle);
}
