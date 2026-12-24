// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Cli.Commands.Chat.Input;
using Foundry.Cli.Commands.Models;
using Foundry.Cli.Commands.Transcribe.Input;
using Foundry.Cli.Sdk;
using Foundry.Cli.Tests.Commands.Transcribe;
using Foundry.Core.Output;
using Foundry.Core.Platform;
using Foundry.Core.Platform.Audio;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Run;

[Trait("Category", "Unit")]
public class RunCommandTreeTests
{
    [Fact]
    public async Task Run_OutputJson_RejectedWithHint()
    {
        var (exitCode, _, jsonWriter) = await InvokeAsync(
            Substitute.For<IModelCatalogService>(),
            Substitute.For<IChatService>(),
            new FakeAudioService(),
            new ScriptedKeyEventReader(supportsKeyUp: false),
            new[] { "--output", "json", "run", "phi-4-mini" });

        Assert.Equal(2, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("INVALID_ARGUMENT", error.GetProperty("code").GetString());
        Assert.Contains("interactive", error.GetProperty("message").GetString()!,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Run_TextModel_RoutesToChatSession()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", ModelType.Chat, cached: true));

        var chat = Substitute.For<IChatService>();
        var session = new EofChatSession();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(session);

        var (exitCode, _, _) = await InvokeAsync(
            catalog, chat, new FakeAudioService(),
            new ScriptedKeyEventReader(supportsKeyUp: false),
            new[] { "run", "phi-4-mini" });

        Assert.Equal(0, exitCode);
        await catalog.Received(1).LoadAsync("phi-4-mini-id", Arg.Any<CancellationToken>());
        await chat.Received(1).CreateSessionAsync("phi-4-mini-id", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_SpeechModel_RoutesToTranscribeBeforeAnyChatSessionIsCreated()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("whisper", Arg.Any<CancellationToken>())
            .Returns(Detail("whisper", ModelType.Speech, cached: true));

        var chat = Substitute.For<IChatService>();
        var reader = new ScriptedKeyEventReader(supportsKeyUp: false);
        reader.Enqueue(TranscribeKey.Eof);

        var (exitCode, _, _) = await InvokeAsync(
            catalog, chat, new FakeAudioService(), reader,
            new[] { "run", "whisper" });

        Assert.Equal(0, exitCode);
        await catalog.Received(1).LoadAsync("whisper-id", Arg.Any<CancellationToken>());
        await chat.DidNotReceive().CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_UnsupportedModelType_RejectsBeforeAnyDownload()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("embed", Arg.Any<CancellationToken>())
            .Returns(Detail("embed", ModelType.Embedding, cached: false));

        var chat = Substitute.For<IChatService>();

        var (exitCode, _, jsonWriter) = await InvokeAsync(
            catalog, chat, new FakeAudioService(),
            new ScriptedKeyEventReader(supportsKeyUp: false),
            new[] { "--output", "text", "run", "embed" });

        Assert.Equal(2, exitCode);
        Assert.Contains("Embedding model", jsonWriter.ToString(), StringComparison.Ordinal);
        await catalog.DidNotReceive().DownloadAsync(
            Arg.Any<string>(), Arg.Any<IProgress<double>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await chat.DidNotReceive().CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_MultimodalModel_RoutesToChatSession()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("vision-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("vision-mini", ModelType.Multimodal, cached: true));

        var chat = Substitute.For<IChatService>();
        var session = new EofChatSession();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(session);

        var (exitCode, _, _) = await InvokeAsync(
            catalog, chat, new FakeAudioService(),
            new ScriptedKeyEventReader(supportsKeyUp: false),
            new[] { "run", "vision-mini" });

        Assert.Equal(0, exitCode);
        await catalog.Received(1).LoadAsync("vision-mini-id", Arg.Any<CancellationToken>());
        await chat.Received(1).CreateSessionAsync("vision-mini-id", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_NoModel_InvokesRunnableVariantPicker()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                Variant("phi-4-mini-cpu", "phi-4-mini", ModelType.Chat),
                Variant("whisper-medium-cpu", "whisper", ModelType.Speech),
                Variant("embed-cpu", "embed", ModelType.Embedding),
            });
        catalog.GetAsync("phi-4-mini-cpu", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", ModelType.Chat, cached: true));

        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new EofChatSession());

        var prompts = new TestPromptService();
        var widths = new ModelCommandTree.VariantPickerLayout(20, 20);
        prompts.EnqueueSelect(new ModelCommandTree.VariantPickerEntry(
            Variant("phi-4-mini-cpu", "phi-4-mini", ModelType.Chat),
            ModelCommandTree.PickerStatus.Cached,
            widths));

        var (exitCode, _, _) = await InvokeAsync(
            catalog, chat, new FakeAudioService(),
            new ScriptedKeyEventReader(supportsKeyUp: false),
            new[] { "run" }, promptOverride: prompts);

        Assert.Equal(0, exitCode);
        await catalog.Received(1).ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>());
        await chat.Received(1).CreateSessionAsync("phi-4-mini-id", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Run_SpeechModel_DoesNotDownloadWhenAlreadyCached()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("whisper", Arg.Any<CancellationToken>())
            .Returns(Detail("whisper", ModelType.Speech, cached: true));

        var reader = new ScriptedKeyEventReader(supportsKeyUp: false);
        reader.Enqueue(TranscribeKey.Eof);

        await InvokeAsync(
            catalog, Substitute.For<IChatService>(), new FakeAudioService(), reader,
            new[] { "run", "whisper" });

        await catalog.DidNotReceive().DownloadAsync(
            Arg.Any<string>(), Arg.Any<IProgress<double>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    private static ModelDetail Detail(string alias, ModelType type, bool cached) => new()
    {
        Alias = alias,
        Id = alias + "-id",
        DisplayName = alias,
        Type = type,
        Device = DeviceKind.Cpu,
        FileSizeMb = 100,
        Cached = cached,
    };

    private static ModelVariantRow Variant(string id, string alias, ModelType type) => new()
    {
        Alias = alias,
        VariantId = id,
        VariantName = id,
        Type = type,
        Device = DeviceKind.Cpu,
    };

    private static async Task<(int ExitCode, TestConsole Console, StringWriter JsonWriter)> InvokeAsync(
        IModelCatalogService catalog,
        IChatService chat,
        IAudioService audio,
        IKeyEventReader keyReader,
        string[] args,
        IPromptService? promptOverride = null)
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = false;
        console.Profile.Width = 200;
        var jsonWriter = new StringWriter();

        var noise = Substitute.For<INoiseSuppressor>();
        noise.SuppressNativeOutput(Arg.Any<NoiseSuppressionLayers>()).Returns(Substitute.For<IDisposable>());
        var mic = Substitute.For<IMicrophoneCapture>();
        mic.IsSupported.Returns(false);

        Func<OutputMode, ServiceProvider> factory = mode =>
        {
            var services = new ServiceCollection();
            services.AddSingleton(catalog);
            services.AddSingleton(chat);
            services.AddSingleton<IResponsesService>(_ => new NoOpResponsesService());
            services.AddSingleton(audio);
            services.AddSingleton<IPromptService>(promptOverride ?? new TestPromptService());
            services.AddSingleton<INoiseSuppressor>(noise);
            services.AddSingleton(mic);
            services.AddSingleton<IAnsiConsole>(console);
            services.AddSingleton(keyReader);
            services.AddSingleton<IChatInputReader>(_ => new EofInputReader());
            services.AddSingleton<IModelDownloadProgressReporter>(_ => new NoOpDownloadReporter());
            if (mode == OutputMode.Json)
            {
                services.AddSingleton<IOutputRenderer>(_ => new Foundry.Core.Output.JsonRenderer(jsonWriter));
            }
            else
            {
                services.AddSingleton<IOutputRenderer>(_ => new Foundry.Cli.Output.TextRenderer(console, jsonWriter));
            }
            return services.BuildServiceProvider();
        };

        var exitCode = await Foundry.Cli.Program.InvokeAsync(
            args,
            errorWriter: jsonWriter,
            rootCommand: Foundry.Cli.Program.BuildRootCommand(factory));
        return (exitCode, console, jsonWriter);
    }

    private sealed class NoOpDownloadReporter : IModelDownloadProgressReporter
    {
        public Task TrackAsync(string label, long? totalBytes, Func<IProgress<double>, Task> download, CancellationToken cancellationToken = default)
            => download(new Progress<double>());
    }

    private sealed class NoOpResponsesService : IResponsesService
    {
        public Task<IResponsesSession> CreateSessionAsync(string aliasOrId, CancellationToken cancellationToken = default)
            => Task.FromResult<IResponsesSession>(new NoOpResponsesSession());
    }

    private sealed class NoOpResponsesSession : IResponsesSession
    {
        public async IAsyncEnumerable<ResponseChunk> StreamResponseAsync(
            IReadOnlyList<ResponseInputTurn> input,
            string? previousResponseId,
            ChatCompletionOptions? options,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class EofInputReader : IChatInputReader
    {
        public Task<string?> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);
    }

    /// <summary>
    /// Minimal chat session that returns no tokens. Combined with the
    /// EOF input reader registered in the test container the ChatLoop sees
    /// a null input on first read and exits - the routing test only cares
    /// that the session was created, not that it produced output.
    /// </summary>
    private sealed class EofChatSession : IChatSession
    {
        public async IAsyncEnumerable<ChatResponse> StreamCompletionAsync(
            IReadOnlyList<ChatMessage> messages,
            ChatCompletionOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
