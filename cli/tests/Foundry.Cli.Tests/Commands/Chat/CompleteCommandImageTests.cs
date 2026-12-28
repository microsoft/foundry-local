// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Foundry.Cli.Sdk;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Platform;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Chat;

[Trait("Category", "Unit")]
public class CompleteCommandImageTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    [Fact]
    public async Task Complete_ImageOnNonMultimodalModel_ExitsTwo_BeforeDownload()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi-4-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("phi-4-mini", cached: false, ModelType.Chat));

        var chat = Substitute.For<IChatService>();
        var responses = new FakeResponsesService();
        var imagePath = WriteTempPng("a.png", MinimalPng(8, 8));

        var (exitCode, _, jsonWriter) = await InvokeAsync(catalog, chat, responses,
            new[] { "--output", "json", "complete", "phi-4-mini", "describe", "--image", imagePath });

        Assert.Equal(2, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.Equal("INVALID_ARGUMENT", doc.RootElement.GetProperty("error").GetProperty("code").GetString());
        Assert.Contains("multimodal", doc.RootElement.GetProperty("error").GetProperty("message").GetString()!,
            StringComparison.OrdinalIgnoreCase);

        await catalog.DidNotReceive().DownloadAsync(
            Arg.Any<string>(), Arg.Any<IProgress<double>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().LoadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await chat.DidNotReceive().CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        Assert.Equal(0, responses.CreatedSessions);
    }

    [Fact]
    public async Task Complete_ImageOnMultimodalModel_RoutesToResponsesService_NotChatService()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("vision-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("vision-mini", cached: true, ModelType.Multimodal));

        var chat = Substitute.For<IChatService>();
        var responses = new FakeResponsesService();
        responses.EnqueueResponse(new[] { "hello", " world" }, terminalResponseId: "resp_1");
        var imagePath = WriteTempPng("a.png", MinimalPng(8, 8));

        var (exitCode, console, _) = await InvokeAsync(catalog, chat, responses,
            new[] { "complete", "vision-mini", "describe this", "--image", imagePath, "--stream" });

        Assert.Equal(0, exitCode);
        Assert.Equal(1, responses.CreatedSessions);
        var call = Assert.Single(responses.Calls);
        Assert.Null(call.PreviousResponseId);
        var turn = Assert.Single(call.Input);
        Assert.Equal(ChatRole.User, turn.Role);
        // Items: text + 1 image
        Assert.Equal(2, turn.Items.Count);
        Assert.Equal(ResponseInputItemKind.Text, turn.Items[0].Kind);
        Assert.Equal("describe this", turn.Items[0].Text);
        Assert.Equal(ResponseInputItemKind.ImageBase64, turn.Items[1].Kind);
        Assert.Equal("image/png", turn.Items[1].ImageMimeType);
        Assert.False(string.IsNullOrEmpty(turn.Items[1].ImageBase64));

        // Streaming output rendered tokens.
        Assert.Contains("hello world", console.Output);
        // Chat service path NOT used.
        await chat.DidNotReceive().CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Complete_ResponsesGenerationLimit_Text_ExitsSevenWithExactHintAndNoRestart()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("vision-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("vision-mini", cached: true, ModelType.Multimodal));

        var chat = Substitute.For<IChatService>();
        var responses = new FakeResponsesService();
        responses.EnqueueFailure(new FoundryException(
            ErrorCode.GenerationLimit,
            "The model reached the output-token limit before producing visible assistant text.",
            "Increase --max-tokens and try again."));
        var imagePath = WriteTempPng("a.png", MinimalPng(8, 8));

        var (exitCode, _, errorWriter) = await InvokeAsync(catalog, chat, responses,
            new[] { "complete", "vision-mini", "describe this", "--image", imagePath });

        Assert.Equal(7, exitCode);
        var error = Regex.Replace(errorWriter.ToString(), @"\x1B\[[0-?]*[ -/]*[@-~]", string.Empty);
        Assert.Contains("output-token limit", error, StringComparison.OrdinalIgnoreCase);
        Assert.Matches(@"Hint:\s*Increase\s+--max-tokens\s+and\s+try\s+again\.", error);
        Assert.DoesNotContain("foundry server stop", error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server start", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Complete_ResponsesGenerationLimit_Json_EmitsOneStableErrorDocument()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("vision-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("vision-mini", cached: true, ModelType.Multimodal));

        var chat = Substitute.For<IChatService>();
        var responses = new FakeResponsesService();
        responses.EnqueueFailure(new FoundryException(
            ErrorCode.GenerationLimit,
            "The model reached the output-token limit before producing visible assistant text.",
            "Increase --max-tokens and try again."));
        var imagePath = WriteTempPng("a.png", MinimalPng(8, 8));

        var (exitCode, _, errorWriter) = await InvokeAsync(catalog, chat, responses,
            new[] { "--output", "json", "complete", "vision-mini", "describe this", "--image", imagePath });

        Assert.Equal(7, exitCode);
        var error = errorWriter.ToString().Trim();
        using var document = JsonDocument.Parse(error);
        var payload = document.RootElement.GetProperty("error");
        Assert.Equal("GENERATION_LIMIT", payload.GetProperty("code").GetString());
        Assert.Equal("Increase --max-tokens and try again.", payload.GetProperty("hint").GetString());
        Assert.DoesNotContain("foundry server stop", error, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server start", error, StringComparison.OrdinalIgnoreCase);
        Assert.Single(error.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Complete_ResponsesOutputLimit_WithPartialText_ExitsZero(bool jsonOutput)
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("vision-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("vision-mini", cached: true, ModelType.Multimodal));

        var chat = Substitute.For<IChatService>();
        var responses = new FakeResponsesService();
        responses.EnqueueChunks(new[]
        {
            new ResponseChunk { ContentDelta = "partial" },
            new ResponseChunk { ResponseId = "resp_limit", FinishReason = "length" },
        });
        var imagePath = WriteTempPng("a.png", MinimalPng(8, 8));
        var arguments = jsonOutput
            ? new[] { "--output", "json", "complete", "vision-mini", "describe this", "--image", imagePath }
            : new[] { "complete", "vision-mini", "describe this", "--image", imagePath };

        var (exitCode, console, jsonWriter) = await InvokeAsync(catalog, chat, responses, arguments);

        Assert.Equal(0, exitCode);
        if (jsonOutput)
        {
            using var document = JsonDocument.Parse(jsonWriter.ToString().Trim());
            Assert.Equal("partial", document.RootElement.GetProperty("text").GetString());
            Assert.False(document.RootElement.TryGetProperty("error", out _));
        }
        else
        {
            Assert.Contains("partial", console.Output);
        }
    }

    [Fact]
    public async Task Complete_MultipleImages_AccumulatedInInputAsImageItems()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("vision-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("vision-mini", cached: true, ModelType.Multimodal));

        var chat = Substitute.For<IChatService>();
        var responses = new FakeResponsesService();
        responses.EnqueueResponse(new[] { "ok" }, terminalResponseId: "resp_x");
        var a = WriteTempPng("a.png", MinimalPng(8, 8));
        var b = WriteTempPng("b.png", MinimalPng(12, 12));

        var (exitCode, _, _) = await InvokeAsync(catalog, chat, responses,
            new[] { "complete", "vision-mini", "compare", "--image", a, "--image", b });

        Assert.Equal(0, exitCode);
        var turn = Assert.Single(responses.Calls).Input.Single();
        Assert.Equal(3, turn.Items.Count);
        Assert.Equal(ResponseInputItemKind.Text, turn.Items[0].Kind);
        Assert.Equal(ResponseInputItemKind.ImageBase64, turn.Items[1].Kind);
        Assert.Equal(ResponseInputItemKind.ImageBase64, turn.Items[2].Kind);
    }

    [Fact]
    public async Task Complete_ImageBeforePrompt_DoesNotConsumePromptToken()
    {
        // Regression: `complete <model> --image <path> "<prompt>"` used to let
        // the multi-valued --image option swallow the positional prompt
        // ("Required argument missing"). The prompt must still bind.
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("vision-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("vision-mini", cached: true, ModelType.Multimodal));

        var chat = Substitute.For<IChatService>();
        var responses = new FakeResponsesService();
        responses.EnqueueResponse(new[] { "ok" }, terminalResponseId: "resp_1");
        var imagePath = WriteTempPng("a.png", MinimalPng(8, 8));

        var (exitCode, _, _) = await InvokeAsync(catalog, chat, responses,
            new[] { "complete", "vision-mini", "--image", imagePath, "describe this" });

        Assert.Equal(0, exitCode);
        var turn = Assert.Single(responses.Calls).Input.Single();
        Assert.Equal(2, turn.Items.Count);
        Assert.Equal(ResponseInputItemKind.Text, turn.Items[0].Kind);
        Assert.Equal("describe this", turn.Items[0].Text);
        Assert.Equal(ResponseInputItemKind.ImageBase64, turn.Items[1].Kind);
    }

    [Fact]
    public async Task Complete_ImageFlagWithoutPath_ExitsTwo()
    {
        // Review feedback: a bare `--image` (no path) must be a parse error, not
        // silently treated as "no image".
        var catalog = Substitute.For<IModelCatalogService>();
        var chat = Substitute.For<IChatService>();
        var responses = new FakeResponsesService();

        var (exitCode, _, _) = await InvokeAsync(catalog, chat, responses,
            new[] { "complete", "vision-mini", "describe", "--image" });

        Assert.Equal(2, exitCode);
        Assert.Equal(0, responses.CreatedSessions);
    }

    [Fact]
    public async Task Complete_JsonOutput_WithImage_DoesNotLeakResponseId()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("vision-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("vision-mini", cached: true, ModelType.Multimodal));

        var chat = Substitute.For<IChatService>();
        var responses = new FakeResponsesService();
        responses.EnqueueResponse(new[] { "a cat" }, terminalResponseId: "resp_secret");
        var path = WriteTempPng("a.png", MinimalPng(8, 8));

        var (exitCode, _, jsonWriter) = await InvokeAsync(catalog, chat, responses,
            new[] { "--output", "json", "complete", "vision-mini", "what?", "--image", path });

        Assert.Equal(0, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.Equal("vision-mini-id", doc.RootElement.GetProperty("model").GetString());
        Assert.Equal("a cat", doc.RootElement.GetProperty("text").GetString());
        // Stable envelope: no response_id surfaced.
        Assert.False(doc.RootElement.TryGetProperty("response_id", out _));
        Assert.False(doc.RootElement.TryGetProperty("responseId", out _));
    }

    [Fact]
    public async Task Complete_Image_AccumulatesRefusalDeltas()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("vision-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("vision-mini", cached: true, ModelType.Multimodal));

        var chat = Substitute.For<IChatService>();
        var responses = new FakeResponsesService();
        responses.EnqueueChunks(new[]
        {
            new ResponseChunk { Refusal = "I can't " },
            new ResponseChunk { Refusal = "help with that." },
            new ResponseChunk { ResponseId = "resp_refusal" },
        });
        var path = WriteTempPng("a.png", MinimalPng(8, 8));

        var (exitCode, console, _) = await InvokeAsync(catalog, chat, responses,
            new[] { "complete", "vision-mini", "what?", "--image", path });

        Assert.Equal(0, exitCode);
        Assert.Contains("I can't help with that.", console.Output);
    }

    [Fact]
    public async Task Complete_JsonOutput_WithImageRefusal_ReturnsRefusalAsText()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("vision-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("vision-mini", cached: true, ModelType.Multimodal));

        var chat = Substitute.For<IChatService>();
        var responses = new FakeResponsesService();
        responses.EnqueueChunks(new[]
        {
            new ResponseChunk { Refusal = "No." },
            new ResponseChunk { ResponseId = "resp_refusal" },
        });
        var path = WriteTempPng("a.png", MinimalPng(8, 8));

        var (exitCode, _, jsonWriter) = await InvokeAsync(catalog, chat, responses,
            new[] { "--output", "json", "complete", "vision-mini", "what?", "--image", path });

        Assert.Equal(0, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.Equal("No.", doc.RootElement.GetProperty("text").GetString());
    }

    [Fact]
    public async Task Complete_ImageMissing_ExitsTwo_BeforeDownload()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("vision-mini", Arg.Any<CancellationToken>())
            .Returns(Detail("vision-mini", cached: false, ModelType.Multimodal));

        var chat = Substitute.For<IChatService>();
        var responses = new FakeResponsesService();

        var (exitCode, _, jsonWriter) = await InvokeAsync(catalog, chat, responses,
            new[] { "--output", "json", "complete", "vision-mini", "x", "--image", @"C:\does_not_exist.png" });

        Assert.Equal(2, exitCode);
        using var doc = JsonDocument.Parse(jsonWriter.ToString().Trim());
        Assert.Equal("INVALID_ARGUMENT", doc.RootElement.GetProperty("error").GetProperty("code").GetString());

        await catalog.DidNotReceive().DownloadAsync(
            Arg.Any<string>(), Arg.Any<IProgress<double>>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
        Assert.Equal(0, responses.CreatedSessions);
    }

    public void Dispose()
    {
        foreach (var f in _tempFiles)
        {
            try { File.Delete(f); }
            catch { }
        }
    }

    private string WriteTempPng(string name, byte[] bytes)
    {
        var path = Path.Combine(Path.GetTempPath(), $"foundry-vision-test-{Guid.NewGuid():N}-{name}");
        File.WriteAllBytes(path, bytes);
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
        IResponsesService responses,
        string[] args)
    {
        var console = new TestConsole();
        console.Profile.Capabilities.Ansi = false;
        console.Profile.Width = 200;
        var jsonWriter = new StringWriter();

        var noise = Substitute.For<INoiseSuppressor>();
        noise.SuppressNativeOutput(Arg.Any<NoiseSuppressionLayers>()).Returns(Substitute.For<IDisposable>());

        Func<OutputMode, ServiceProvider> factory = mode =>
        {
            var services = new ServiceCollection();
            services.AddSingleton(catalog);
            services.AddSingleton(chat);
            services.AddSingleton(responses);
            services.AddSingleton<IPromptService>(new TestPromptService());
            services.AddSingleton<INoiseSuppressor>(noise);
            services.AddSingleton<IAnsiConsole>(console);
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
