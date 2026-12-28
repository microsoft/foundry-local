// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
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
public class ChatCommandImageFlagTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    [Fact]
    public async Task Chat_ImageOnNonMultimodalModel_ExitsTwo_BeforeAnyDownload()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", ModelType.Chat, cached: false));

        var chat = Substitute.For<IChatService>();
        var responses = new FakeResponsesService();
        var imagePath = WriteTempPng("a.png");

        var (exitCode, _, output) = await InvokeAsync(
            catalog, chat, responses,
            new[] { "chat", "phi-4-mini", "--image", imagePath });

        Assert.Equal(2, exitCode);
        Assert.Contains("multimodal", output.ToString(), StringComparison.OrdinalIgnoreCase);

        await catalog.DidNotReceive().DownloadAsync(
            Arg.Any<string>(), Arg.Any<IProgress<double>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await chat.DidNotReceive().CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Equal(0, responses.CreatedSessions);
    }

    [Fact]
    public async Task Chat_MissingImagePath_ExitsTwo_BeforeAnyDownload()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("vision-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("vision-mini", ModelType.Multimodal, cached: false));

        var chat = Substitute.For<IChatService>();
        var responses = new FakeResponsesService();

        var (exitCode, _, _) = await InvokeAsync(
            catalog, chat, responses,
            new[] { "chat", "vision-mini", "--image", @"C:\does_not_exist.png" });

        Assert.Equal(2, exitCode);
        await catalog.DidNotReceive().DownloadAsync(
            Arg.Any<string>(), Arg.Any<IProgress<double>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    public void Dispose()
    {
        foreach (var f in _tempFiles)
        {
            try { File.Delete(f); }
            catch { }
        }
    }

    private string WriteTempPng(string name)
    {
        var path = Path.Combine(Path.GetTempPath(), $"foundry-chat-image-test-{Guid.NewGuid():N}-{name}");
        File.WriteAllBytes(path, MinimalPng(8, 8));
        _tempFiles.Add(path);
        return path;
    }

    private static byte[] MinimalPng(int width, int height)
    {
        var bytes = new byte[64];
        bytes[0] = 0x89; bytes[1] = 0x50; bytes[2] = 0x4E; bytes[3] = 0x47;
        bytes[4] = 0x0D; bytes[5] = 0x0A; bytes[6] = 0x1A; bytes[7] = 0x0A;
        bytes[16] = (byte)((width >> 24) & 0xFF);
        bytes[17] = (byte)((width >> 16) & 0xFF);
        bytes[18] = (byte)((width >> 8) & 0xFF);
        bytes[19] = (byte)(width & 0xFF);
        bytes[20] = (byte)((height >> 24) & 0xFF);
        bytes[21] = (byte)((height >> 16) & 0xFF);
        bytes[22] = (byte)((height >> 8) & 0xFF);
        bytes[23] = (byte)(height & 0xFF);
        return bytes;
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

    private static async Task<(int ExitCode, TestConsole Console, StringWriter Output)> InvokeAsync(
        IModelCatalogService catalog,
        IChatService chat,
        IResponsesService responses,
        string[] args)
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = false;
        console.Profile.Width = 200;
        var outputWriter = new StringWriter();

        var noise = Substitute.For<INoiseSuppressor>();
        noise.SuppressNativeOutput(Arg.Any<NoiseSuppressionLayers>()).Returns(Substitute.For<IDisposable>());
        var mic = Substitute.For<IMicrophoneCapture>();
        mic.IsSupported.Returns(false);
        var audio = Substitute.For<IAudioService>();

        Func<OutputMode, ServiceProvider> factory = mode =>
        {
            var services = new ServiceCollection();
            services.AddSingleton(catalog);
            services.AddSingleton(chat);
            services.AddSingleton(responses);
            services.AddSingleton(audio);
            services.AddSingleton<IPromptService>(new TestPromptService());
            services.AddSingleton<INoiseSuppressor>(noise);
            services.AddSingleton(mic);
            services.AddSingleton<IAnsiConsole>(console);
            services.AddSingleton<IKeyEventReader>(new ScriptedKeyEventReader(supportsKeyUp: false));
            services.AddSingleton<IChatInputReader>(_ => new EofInputReader());
            services.AddSingleton<IModelDownloadProgressReporter>(_ => new NoOpDownloadReporter());
            services.AddSingleton<IOutputRenderer>(_ => new Foundry.Cli.Output.TextRenderer(console, outputWriter));
            return services.BuildServiceProvider();
        };

        var exitCode = await Foundry.Cli.Program.InvokeAsync(
            args,
            errorWriter: outputWriter,
            rootCommand: Foundry.Cli.Program.BuildRootCommand(factory));
        return (exitCode, console, outputWriter);
    }

    private sealed class NoOpDownloadReporter : IModelDownloadProgressReporter
    {
        public Task TrackAsync(string label, long? totalBytes, Func<IProgress<double>, Task> download, CancellationToken cancellationToken = default)
            => download(new Progress<double>());
    }

    private sealed class EofInputReader : IChatInputReader
    {
        public Task<string?> ReadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(null);
    }
}
