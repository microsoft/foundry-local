// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Cli.Commands.Models;
using Foundry.Cli.Commands.Transcribe;
using Foundry.Cli.Commands.Transcribe.Input;
using Foundry.Cli.Sdk;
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

namespace Foundry.Cli.Tests.Commands.Transcribe;

[Trait("Category", "Unit")]
public class TranscribeCommandTreeTests
{
    [Fact]
    public async Task Transcribe_OutputJson_RejectedWithHint()
    {
        var (exitCode, _, jsonWriter) = await InvokeAsync(
            Substitute.For<IModelCatalogService>(),
            new FakeAudioService(),
            new ScriptedKeyEventReader(supportsKeyUp: false),
            new[] { "--output", "json", "transcribe", "--model", "whisper" });

        Assert.Equal(2, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("INVALID_ARGUMENT", error.GetProperty("code").GetString());
        Assert.Contains("interactive", error.GetProperty("message").GetString()!,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Transcribe_NonSpeechModel_RedirectsToChatBeforeAnyDownload()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", ModelType.Chat, cached: false));

        var (exitCode, _, _) = await InvokeAsync(
            catalog, new FakeAudioService(),
            new ScriptedKeyEventReader(supportsKeyUp: false),
            new[] { "transcribe", "--model", "phi-4-mini" });

        Assert.Equal(2, exitCode);
        await catalog.DidNotReceive().DownloadAsync(
            Arg.Any<string>(), Arg.Any<IProgress<double>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Transcribe_SpeechModel_LoadsAndExitsCleanlyOnEof()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("whisper", Arg.Any<CancellationToken>())
            .Returns(Detail("whisper", ModelType.Speech, cached: true));

        var audio = new FakeAudioService();
        var reader = new ScriptedKeyEventReader(supportsKeyUp: false);
        reader.Enqueue(TranscribeKey.Eof);

        var (exitCode, _, _) = await InvokeAsync(
            catalog, audio, reader, new[] { "transcribe", "--model", "whisper" });

        Assert.Equal(0, exitCode);
        await catalog.Received(1).LoadAsync("whisper-id", Arg.Any<CancellationToken>());
        Assert.Equal(1, reader.DisposeCalls);
    }

    [Fact]
    public async Task Transcribe_SpeechModel_ExitsCleanlyOnSlashExit()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("whisper", Arg.Any<CancellationToken>())
            .Returns(Detail("whisper", ModelType.Speech, cached: true));

        var reader = new ScriptedKeyEventReader(supportsKeyUp: false);
        // Type "/exit\n"
        foreach (var c in "/exit") reader.Enqueue(TranscribeKey.Char(c));
        reader.Enqueue(TranscribeKey.Enter);

        var (exitCode, _, _) = await InvokeAsync(
            catalog, new FakeAudioService(), reader,
            new[] { "transcribe", "--model", "whisper" });

        Assert.Equal(0, exitCode);
    }

    [Fact]
    public async Task Transcribe_NoModel_InvokesSpeechVariantPicker()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                Variant("phi-4-mini-cpu", "phi-4-mini", ModelType.Chat),
                Variant("whisper-medium-cpu", "whisper", ModelType.Speech),
            });
        catalog.GetAsync("whisper-medium-cpu", Arg.Any<CancellationToken>())
            .Returns(Detail("whisper", ModelType.Speech, cached: true));

        var prompts = new TestPromptService();
        // Picker now uses ModelCommandTree.VariantPickerEntry with a speech-only
        // filter so the picker UX matches the chat picker (status glyph + aligned
        // columns). Test enqueues the same entry type the production picker
        // surfaces via SelectAsync.
        var loadedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var widths = new ModelCommandTree.VariantPickerLayout(20, 20);
        prompts.EnqueueSelect(new ModelCommandTree.VariantPickerEntry(
            Variant("whisper-medium-cpu", "whisper", ModelType.Speech),
            ModelCommandTree.PickerStatus.Available,
            widths));

        var reader = new ScriptedKeyEventReader(supportsKeyUp: false);
        reader.Enqueue(TranscribeKey.Eof);

        var (exitCode, _, _) = await InvokeAsync(
            catalog, new FakeAudioService(), reader,
            new[] { "transcribe" }, promptOverride: prompts);

        Assert.Equal(0, exitCode);
        await catalog.Received(1).ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Transcribe_File_WithoutModel_ReturnsInvalidArgumentWithoutPicker()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        var tempFile = Path.Combine(Path.GetTempPath(), $"foundry-transcribe-{Guid.NewGuid():N}.wav");
        await File.WriteAllBytesAsync(tempFile, new byte[] { 0, 1, 2, 3 });
        try
        {
            var (exitCode, _, jsonWriter) = await InvokeAsync(
                catalog,
                new FakeAudioService(),
                new ScriptedKeyEventReader(supportsKeyUp: false),
                new[] { "--output", "json", "transcribe", "--file", tempFile });

            Assert.Equal(2, exitCode);
            using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
            var error = doc.RootElement.GetProperty("error");
            Assert.Equal("INVALID_ARGUMENT", error.GetProperty("code").GetString());
            Assert.Contains("--model", error.GetProperty("message").GetString()!, StringComparison.Ordinal);
            await catalog.DidNotReceive().ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>());
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Transcribe_File_TextOutput_WritesTranscriptAndReturnsZero()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("whisper", Arg.Any<CancellationToken>())
            .Returns(Detail("whisper", ModelType.Speech, cached: true));

        var audio = new FakeAudioService
        {
            LiveSupported = false,
            TranscribeFileResult = new TranscriptionResult
            {
                Text = "hello from file",
                Language = "en",
                DurationSeconds = 1.25,
            },
        };

        var tempFile = Path.Combine(Path.GetTempPath(), $"foundry-transcribe-{Guid.NewGuid():N}.wav");
        await File.WriteAllBytesAsync(tempFile, new byte[] { 0, 1, 2, 3 });
        try
        {
            var (exitCode, console, _) = await InvokeAsync(
                catalog, audio,
                new ScriptedKeyEventReader(supportsKeyUp: false),
                new[] { "transcribe", "--model", "whisper", "--file", tempFile });

            Assert.Equal(0, exitCode);
            Assert.Single(audio.TranscribeFileCalls);
            Assert.Equal(Path.GetFullPath(tempFile), audio.TranscribeFileCalls[0]);
            Assert.Equal("hello from file\n", console.Output);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Transcribe_File_JsonOutput_EmitsTranscribeCommandResponse()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("whisper", Arg.Any<CancellationToken>())
            .Returns(Detail("whisper", ModelType.Speech, cached: true));

        var audio = new FakeAudioService
        {
            LiveSupported = false,
            TranscribeFileResult = new TranscriptionResult
            {
                Text = "scripted",
                Language = "en",
                DurationSeconds = 2.5,
            },
        };

        var tempFile = Path.Combine(Path.GetTempPath(), $"foundry-transcribe-{Guid.NewGuid():N}.wav");
        await File.WriteAllBytesAsync(tempFile, new byte[] { 0, 1, 2, 3 });
        try
        {
            var (exitCode, _, jsonWriter) = await InvokeAsync(
                catalog, audio,
                new ScriptedKeyEventReader(supportsKeyUp: false),
                new[] { "--output", "json", "transcribe", "--model", "whisper", "--file", tempFile });

            Assert.Equal(0, exitCode);
            using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
            var root = doc.RootElement;
            Assert.Equal("whisper-id", root.GetProperty("model").GetString());
            Assert.Equal(Path.GetFullPath(tempFile), root.GetProperty("file").GetString());
            Assert.Equal("scripted", root.GetProperty("text").GetString());
            Assert.Equal("en", root.GetProperty("language").GetString());
            Assert.Equal(2.5, root.GetProperty("durationSeconds").GetDouble());
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Transcribe_File_LiveOnlyModel_ReturnsInvalidArgumentWithHint()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("nemotron", Arg.Any<CancellationToken>())
            .Returns(Detail("nemotron", ModelType.Speech, cached: true));

        var audio = new FakeAudioService { LiveSupported = true };

        var tempFile = Path.Combine(Path.GetTempPath(), $"foundry-transcribe-{Guid.NewGuid():N}.wav");
        await File.WriteAllBytesAsync(tempFile, new byte[] { 0, 1, 2, 3 });
        try
        {
            var (exitCode, _, jsonWriter) = await InvokeAsync(
                catalog, audio,
                new ScriptedKeyEventReader(supportsKeyUp: false),
                new[] { "--output", "json", "transcribe", "--model", "nemotron", "--file", tempFile });

            Assert.Equal(2, exitCode);
            using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
            var error = doc.RootElement.GetProperty("error");
            Assert.Equal("INVALID_ARGUMENT", error.GetProperty("code").GetString());
            Assert.Contains("live-streaming", error.GetProperty("message").GetString()!, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(audio.TranscribeFileCalls);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public async Task Transcribe_File_MissingPath_ReturnsInvalidArgument()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("whisper", Arg.Any<CancellationToken>())
            .Returns(Detail("whisper", ModelType.Speech, cached: true));

        var missing = Path.Combine(Path.GetTempPath(), $"foundry-missing-{Guid.NewGuid():N}.wav");

        var (exitCode, _, jsonWriter) = await InvokeAsync(
            catalog, new FakeAudioService { LiveSupported = false },
            new ScriptedKeyEventReader(supportsKeyUp: false),
            new[] { "--output", "json", "transcribe", "--model", "whisper", "--file", missing });

        Assert.Equal(2, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("INVALID_ARGUMENT", error.GetProperty("code").GetString());
        Assert.Contains("not found", error.GetProperty("message").GetString()!, StringComparison.OrdinalIgnoreCase);
    }

    private static ModelDetail Detail(string alias, ModelType type, bool cached) => new()
    {
        Alias = alias,
        Id = alias + "-id",
        DisplayName = alias,
        Type = type,
        Device = DeviceKind.Cpu,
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
            services.AddSingleton(audio);
            services.AddSingleton<IPromptService>(promptOverride ?? new TestPromptService());
            services.AddSingleton<INoiseSuppressor>(noise);
            services.AddSingleton(mic);
            services.AddSingleton<IAnsiConsole>(console);
            services.AddSingleton(keyReader);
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
}
