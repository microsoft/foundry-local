// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Chat.Input;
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

namespace Foundry.Cli.Tests.Commands.Chat;

[Trait("Category", "Unit")]
public class CompleteCommandTests
{
    [Fact]
    public async Task Complete_StreamFailure_FinishesPartialOutputLine()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RecordingChatSession(
                ["partial"],
                failure: new IOException("stream failed")));

        var (exitCode, console, _) = await InvokeAsync(catalog, chat,
            ["complete", "phi-4-mini", "x", "--stream"]);

        Assert.NotEqual(0, exitCode);
        Assert.EndsWith("partial\n", console.Output.Replace("\r\n", "\n", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("say hi")]
    [InlineData("@media queries in CSS")]
    public async Task Complete_KnownAlias_ResolvesAndStreamsResponse(string prompt)
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));

        var chat = Substitute.For<IChatService>();
        var session = new RecordingChatSession(new[] { "hello", " world" });
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(session);

        var (exitCode, console, _) = await InvokeAsync(catalog, chat,
            new[] { "complete", "phi-4-mini", prompt });

        Assert.Equal(0, exitCode);
        Assert.Single(session.Calls);
        // User prompt forwarded.
        Assert.Equal(prompt, session.Calls[0].Messages[^1].Content);
        await catalog.Received(1).LoadAsync("phi-4-mini-id", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Complete_StreamsRawTokens_ToConsoleWhenStreamFlagSet()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RecordingChatSession(new[] { "abc", "def" }));

        var (exitCode, console, _) = await InvokeAsync(catalog, chat,
            new[] { "complete", "phi-4-mini", "x", "--stream" });

        Assert.Equal(0, exitCode);
        Assert.Contains("abcdef", console.Output);
    }

    [Theory]
    [InlineData(ModelType.Speech, "speech model", "transcribe")]
    [InlineData(ModelType.Embedding, "an embedding model", "foundry embed model")]
    [InlineData(ModelType.Ranking, "ranking model", "rank")]
    [InlineData(ModelType.Decision, "decision model", "decide")]
    public async Task Complete_NonChatModel_RedirectsBeforeAnyDownload(
        ModelType type,
        string expectedMessage,
        string expectedHint)
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("model", Arg.Any<CancellationToken>())
            .Returns(Detail("model", cached: false, type));

        var chat = Substitute.For<IChatService>();

        var (exitCode, _, jsonWriter) = await InvokeAsync(catalog, chat,
            new[] { "--output", "json", "complete", "model", "hi" });

        Assert.Equal(2, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.Equal("INVALID_ARGUMENT", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains(expectedMessage, doc.RootElement.GetProperty("error").GetProperty("message").GetString()!,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains(expectedHint, doc.RootElement.GetProperty("error").GetProperty("hint").GetString()!,
            StringComparison.OrdinalIgnoreCase);

        await catalog.DidNotReceive().DownloadAsync(
            Arg.Any<string>(), Arg.Any<IProgress<double>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await chat.DidNotReceive().CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chat_EmbeddingModel_RedirectsBeforeDownloadOrLoad(bool cached)
    {
        var detail = Detail("mini-lm", cached, ModelType.Embedding);
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync(detail.Id, Arg.Any<CancellationToken>()).Returns(detail);
        var chat = Substitute.For<IChatService>();

        var (exitCode, _, output) = await InvokeAsync(catalog, chat, ["chat", detail.Id]);

        await catalog.DidNotReceive().DownloadAsync(
            Arg.Any<string>(), Arg.Any<IProgress<double>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await chat.DidNotReceive().CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Equal(2, exitCode);
        Assert.Contains("an embedding model", output.ToString());
        Assert.Contains("foundry embed mini-lm --help", output.ToString());
    }

    [Fact]
    public async Task Complete_InvalidTemperature_ExitsTwo()
    {
        var (exitCode, _, _) = await InvokeAsync(
            Substitute.For<IModelCatalogService>(),
            Substitute.For<IChatService>(),
            new[] { "complete", "phi-4-mini", "x", "--temperature", "1.5" });

        Assert.Equal(2, exitCode);
    }

    [Fact]
    public async Task Complete_InvalidMaxTokens_ExitsTwo()
    {
        var (exitCode, _, _) = await InvokeAsync(
            Substitute.For<IModelCatalogService>(),
            Substitute.For<IChatService>(),
            new[] { "complete", "phi-4-mini", "x", "--max-tokens", "0" });

        Assert.Equal(2, exitCode);
    }

    [Fact]
    public async Task Complete_ForwardsTemperatureAndMaxTokens()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));
        var session = new RecordingChatSession(new[] { "ok" });
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(session);

        await InvokeAsync(catalog, chat,
            new[] { "complete", "phi-4-mini", "x", "--max-tokens", "42", "--temperature", "0.3" });

        var call = Assert.Single(session.Calls);
        Assert.NotNull(call.Options);
        Assert.Equal(42, call.Options!.MaxTokens);
        Assert.Equal(0.3, call.Options.Temperature);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Complete_TextOutput_DefaultOmitsGenerationDiagnostics(bool stream)
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RecordingChatSession(
                ["answer"],
                finishReason: "stop",
                promptTokens: 8,
                completionTokens: 2));
        using var metrics = new StringWriter();

        var (exitCode, console, _) = await InvokeAsync(
            catalog,
            chat,
            stream
                ? ["complete", "phi-4-mini", "x", "--stream"]
                : ["complete", "phi-4-mini", "x"],
            metrics);

        Assert.Equal(0, exitCode);
        Assert.Equal("answer", console.Output.TrimEnd('\r', '\n'));
        Assert.DoesNotContain("Usage:", console.Output, StringComparison.Ordinal);
        Assert.Equal(string.Empty, metrics.ToString());
    }

    [Fact]
    public void GenerationMetricsWriter_NormalStop_OmitsRoutineFinishAndRedundantTotal()
    {
        var line = GenerationMetricsWriter.Format(new GenerationResult(
            "answer",
            string.Empty,
            "stop",
            new GenerationUsage(8, 2, 10),
            new GenerationTiming(
                TimeSpan.FromMilliseconds(180),
                TimeSpan.FromSeconds(1.4),
                1.43),
            ResponseId: null));

        Assert.Equal(
            "Generation: 8 prompt | 2 completion | TTFT 180 ms | elapsed 1.4 s | output 1.43 tokens/sec",
            line);
        Assert.DoesNotContain("finish stop", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("10 total", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("length")]
    [InlineData("max_tokens")]
    [InlineData("max_output_tokens")]
    public void GenerationMetricsWriter_OutputLimit_UsesPlainLanguage(string finishReason)
    {
        var line = GenerationMetricsWriter.Format(new GenerationResult(
            "answer",
            string.Empty,
            finishReason,
            new GenerationUsage(8, 2, 10),
            new GenerationTiming(
                TimeToFirstToken: null,
                TimeSpan.FromMilliseconds(20),
                OutputTokensPerSecond: null),
            ResponseId: null));

        Assert.Equal(
            "Generation: 8 prompt | 2 completion | Output limit reached. | elapsed 20 ms",
            line);
        Assert.DoesNotContain($"finish {finishReason}", line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("10 total", line, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Complete_TextVerbose_WritesOneCombinedGenerationLineToStderr(bool stream)
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RecordingChatSession(
                ["answer"],
                finishReason: "length",
                promptTokens: 8,
                completionTokens: 2));
        using var metrics = new StringWriter();

        var args = stream
            ? new[] { "complete", "phi-4-mini", "x", "--stream", "--verbose" }
            : new[] { "complete", "phi-4-mini", "x", "--verbose" };
        var (exitCode, console, _) = await InvokeAsync(catalog, chat, args, metrics);

        Assert.Equal(0, exitCode);
        Assert.Equal("answer", console.Output.TrimEnd('\r', '\n'));
        var line = Assert.Single(
            metrics.ToString().Split(
                [Environment.NewLine],
                StringSplitOptions.RemoveEmptyEntries));
        Assert.StartsWith("Generation: ", line, StringComparison.Ordinal);
        Assert.Contains("8 prompt", line, StringComparison.Ordinal);
        Assert.Contains("2 completion", line, StringComparison.Ordinal);
        Assert.DoesNotContain("10 total", line, StringComparison.Ordinal);
        Assert.Contains("Output limit reached.", line, StringComparison.Ordinal);
        Assert.DoesNotContain("finish length", line, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("elapsed", line, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Complete_JsonVerbose_WritesOnePureDocumentWithoutGenerationDiagnostics()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RecordingChatSession(
                ["answer"],
                finishReason: "length",
                promptTokens: 8,
                completionTokens: 2));
        using var metrics = new StringWriter();

        var (exitCode, console, stdout) = await InvokeAsync(
            catalog,
            chat,
            ["complete", "phi-4-mini", "x", "--output", "json", "--verbose"],
            metrics);

        Assert.Equal(0, exitCode);
        Assert.Equal(string.Empty, console.Output);
        using var document = JsonDocument.Parse(stdout.ToString());
        Assert.Equal("length", document.RootElement.GetProperty("finishReason").GetString());
        var usage = document.RootElement.GetProperty("usage");
        Assert.Equal(8, usage.GetProperty("promptTokens").GetInt64());
        Assert.Equal(2, usage.GetProperty("completionTokens").GetInt64());
        Assert.Equal(10, usage.GetProperty("totalTokens").GetInt64());
        Assert.DoesNotContain("Generation:", stdout.ToString(), StringComparison.Ordinal);
        Assert.Equal(string.Empty, metrics.ToString());
    }

    [Fact]
    public async Task Complete_Json_OmitsUnavailableFinishReasonAndUsage()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RecordingChatSession(["answer"], finishReason: null));

        var (exitCode, _, stdout) = await InvokeAsync(
            catalog,
            chat,
            ["complete", "phi-4-mini", "x", "--output", "json"]);

        Assert.Equal(0, exitCode);
        using var document = JsonDocument.Parse(stdout.ToString());
        Assert.False(document.RootElement.TryGetProperty("finishReason", out _));
        Assert.False(document.RootElement.TryGetProperty("usage", out _));
    }

    [Fact]
    public async Task Complete_WhitespaceOnlyTerminal_FailsInsteadOfReturningEmptySuccess()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RecordingChatSession(["\r\n", "  "], finishReason: "stop"));

        var (exitCode, _, _) = await InvokeAsync(
            catalog,
            chat,
            ["complete", "phi-4-mini", "x"]);

        Assert.NotEqual(0, exitCode);
    }

    [Fact]
    public async Task Complete_VerboseError_DoesNotWriteGenerationDiagnostics()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RecordingChatSession(
                ["partial"],
                failure: new Foundry.Core.Errors.ServerException("generation failed")));
        using var metrics = new StringWriter();

        var (exitCode, _, _) = await InvokeAsync(
            catalog,
            chat,
            ["complete", "phi-4-mini", "x", "--stream", "--verbose"],
            metrics);

        Assert.NotEqual(0, exitCode);
        Assert.Equal(string.Empty, metrics.ToString());
    }

    [Fact]
    public async Task Complete_VerboseCancellation_DoesNotWriteGenerationDiagnostics()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RecordingChatSession(
                ["partial"],
                failure: new OperationCanceledException("generation cancelled")));
        using var metrics = new StringWriter();

        var (exitCode, _, _) = await InvokeAsync(
            catalog,
            chat,
            ["complete", "phi-4-mini", "x", "--stream", "--verbose"],
            metrics);

        Assert.NotEqual(0, exitCode);
        Assert.Equal(string.Empty, metrics.ToString());
    }

    [Theory]
    [InlineData(false, "\n\n", "# Heading")]
    [InlineData(true, "\n\n", "# Heading")]
    [InlineData(false, "\n    ", "code")]
    [InlineData(true, "\n    ", "code")]
    public async Task Complete_TextOutput_LeadingWhitespaceIsChunkIndependent(
        bool stream,
        string leadingWhitespace,
        string visibleText)
    {
        var args = stream
            ? new[] { "complete", "phi-4-mini", "x", "--stream" }
            : new[] { "complete", "phi-4-mini", "x" };

        var unsplitCatalog = Substitute.For<IModelCatalogService>();
        unsplitCatalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));
        var unsplitChat = Substitute.For<IChatService>();
        unsplitChat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RecordingChatSession([leadingWhitespace + visibleText]));

        var splitCatalog = Substitute.For<IModelCatalogService>();
        splitCatalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));
        var splitChat = Substitute.For<IChatService>();
        splitChat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RecordingChatSession([leadingWhitespace, visibleText]));

        var unsplit = await InvokeAsync(unsplitCatalog, unsplitChat, args);
        var split = await InvokeAsync(splitCatalog, splitChat, args);

        Assert.Equal(0, unsplit.ExitCode);
        Assert.Equal(0, split.ExitCode);
        Assert.Equal(unsplit.Console.Output, split.Console.Output);
        Assert.False(split.Console.Output.StartsWith('\r'));
        Assert.False(split.Console.Output.StartsWith('\n'));
    }

    [Theory]
    [InlineData("\n\n", "# Heading", "# Heading")]
    [InlineData("\n    ", "code", "    code")]
    public async Task Complete_Json_LeadingWhitespaceIsChunkIndependent(
        string leadingWhitespace,
        string visibleText,
        string expected)
    {
        var unsplitCatalog = Substitute.For<IModelCatalogService>();
        unsplitCatalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));
        var unsplitChat = Substitute.For<IChatService>();
        unsplitChat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RecordingChatSession([leadingWhitespace + visibleText]));

        var splitCatalog = Substitute.For<IModelCatalogService>();
        splitCatalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));
        var splitChat = Substitute.For<IChatService>();
        splitChat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RecordingChatSession([leadingWhitespace, visibleText]));

        var unsplit = await InvokeAsync(
            unsplitCatalog,
            unsplitChat,
            ["complete", "phi-4-mini", "x", "--output", "json"]);
        var split = await InvokeAsync(
            splitCatalog,
            splitChat,
            ["complete", "phi-4-mini", "x", "--output", "json"]);

        Assert.Equal(0, unsplit.ExitCode);
        Assert.Equal(0, split.ExitCode);
        using var unsplitDocument = JsonDocument.Parse(unsplit.JsonWriter.ToString());
        using var splitDocument = JsonDocument.Parse(split.JsonWriter.ToString());
        Assert.Equal(expected, unsplitDocument.RootElement.GetProperty("text").GetString());
        Assert.Equal(expected, splitDocument.RootElement.GetProperty("text").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Chat_Verbose_OmitsStartupMetricsNoticeAndAutomaticFooter(bool optionBeforeCommand)
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RecordingChatSession(
                ["answer"],
                finishReason: "stop",
                promptTokens: 8,
                completionTokens: 2));
        var args = optionBeforeCommand
            ? new[] { "--verbose", "chat", "phi-4-mini" }
            : new[] { "chat", "phi-4-mini", "--verbose" };
        using var metrics = new StringWriter();

        var (exitCode, console, _) = await InvokeAsync(catalog, chat, args, metrics);

        Assert.Equal(0, exitCode);
        Assert.Equal(
            1,
            console.Output.Split(
                "Type /help to see chat commands, /exit to quit.",
                StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("/context", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Verbose generation metrics", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Usage:", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Client-observed", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Client-observed", metrics.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_NonVerboseChat_OmitsContextGuidanceAndAutomaticFooter()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: true, ModelType.Chat));
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new RecordingChatSession(
                ["answer"],
                finishReason: "stop",
                promptTokens: 8,
                completionTokens: 2));

        var (exitCode, console, _) = await InvokeAsync(
            catalog,
            chat,
            ["run", "phi-4-mini"]);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("/context", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Usage:", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("Client-observed", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_VerboseSpeech_RoutesToTranscriptionWithoutChatGuidance()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("whisper", Arg.Any<CancellationToken>())
            .Returns(Detail("whisper", cached: true, ModelType.Speech));
        var chat = Substitute.For<IChatService>();

        var (exitCode, console, _) = await InvokeAsync(
            catalog,
            chat,
            ["run", "whisper", "--verbose"]);

        Assert.Equal(0, exitCode);
        Assert.DoesNotContain("/context", console.Output, StringComparison.Ordinal);
        await chat.DidNotReceive().CreateSessionAsync(
            Arg.Any<string>(),
            Arg.Any<CancellationToken>());
    }

    private static ModelDetail Detail(string alias, bool cached, ModelType type) => new()
    {
        Alias = alias,
        Id = alias + "-id",
        DisplayName = alias,
        Type = type,
        Device = DeviceKind.Cpu,
        FileSizeMb = 100,
        Cached = cached,
    };

    private static async Task<(int ExitCode, TestConsole Console, StringWriter JsonWriter)> InvokeAsync(
        IModelCatalogService catalog,
        IChatService chat,
        string[] args,
        StringWriter? metricsWriter = null)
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
            services.AddSingleton<IResponsesService>(_ => new FakeResponsesService());
            services.AddSingleton<IAudioService>(_ => new FakeAudioService());
            services.AddSingleton<IPromptService>(new TestPromptService());
            services.AddSingleton<INoiseSuppressor>(noise);
            services.AddSingleton(mic);
            services.AddSingleton<IAnsiConsole>(console);
            services.AddSingleton<IKeyEventReader>(
                _ => new ScriptedKeyEventReader(supportsKeyUp: false));
            services.AddSingleton<IChatInputReader>(
                _ => new QueueInputReader(["question", null]));
            services.AddSingleton<IModelDownloadProgressReporter>(_ => new NoOpDownloadReporter());
            services.AddSingleton<TimeProvider>(TimeProvider.System);
            if (metricsWriter is not null)
            {
                services.AddSingleton(new GenerationMetricsWriter(metricsWriter));
            }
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

    private sealed class QueueInputReader(string?[] inputs) : IChatInputReader
    {
        private readonly Queue<string?> _inputs = new(inputs);

        public Task<string?> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_inputs.Count > 0 ? _inputs.Dequeue() : null);
    }

    private sealed class RecordingChatSession : IChatSession
    {
        private readonly string[] _tokens;
        private readonly string? _finishReason;
        private readonly int? _promptTokens;
        private readonly int? _completionTokens;
        private readonly Exception? _failure;
        public List<RecordedCall> Calls { get; } = new();

        public RecordingChatSession(
            string[] tokens,
            string? finishReason = "stop",
            int? promptTokens = null,
            int? completionTokens = null,
            Exception? failure = null)
        {
            _tokens = tokens;
            _finishReason = finishReason;
            _promptTokens = promptTokens;
            _completionTokens = completionTokens;
            _failure = failure;
        }

        public async IAsyncEnumerable<ChatResponse> StreamCompletionAsync(
            IReadOnlyList<ChatMessage> messages,
            ChatCompletionOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Calls.Add(new RecordedCall(messages, options));
            foreach (var t in _tokens)
            {
                await Task.Yield();
                yield return new ChatResponse { ContentDelta = t };
            }
            if (_failure is not null)
            {
                throw _failure;
            }
            yield return new ChatResponse
            {
                IsTerminal = true,
                FinishReason = _finishReason,
                PromptTokens = _promptTokens,
                CompletionTokens = _completionTokens,
            };
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public sealed record RecordedCall(IReadOnlyList<ChatMessage> Messages, ChatCompletionOptions? Options);
    }
}
