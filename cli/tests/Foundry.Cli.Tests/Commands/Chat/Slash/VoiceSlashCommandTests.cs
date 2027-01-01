// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Chat.Slash;
using Foundry.Cli.Commands.Models;
using Foundry.Cli.Commands.Transcribe;
using Foundry.Cli.Commands.Transcribe.Input;
using Foundry.Cli.Tests.Commands.Transcribe;
using Foundry.Core.Output;
using Foundry.Core.Platform;
using Foundry.Core.Platform.Audio;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using NSubstitute;

namespace Foundry.Cli.Tests.Commands.Chat.Slash;

[Trait("Category", "Unit")]
public class VoiceSlashCommandTests
{
    [Fact]
    public async Task ExecuteAsync_Model_SetsSpeechModelAndLoadsIt()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("whisper", Arg.Any<CancellationToken>()).Returns(SpeechDetail("whisper", cached: true));
        var loaded = new List<string>();
        var command = BuildCommand(catalog, out var ctx, ensureLoaded: (m, _) =>
        {
            loaded.Add(m.Id);
            return Task.CompletedTask;
        });

        await command.ExecuteAsync(ctx, "model whisper", CancellationToken.None);

        Assert.Equal(new[] { "whisper-id" }, loaded);
        Assert.Contains("Voice model set to whisper.", ((CapturingRenderer)ctx.Renderer).Infos);
    }

    [Fact]
    public async Task ExecuteAsync_Model_RejectsNonSpeechModel()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("phi", Arg.Any<CancellationToken>()).Returns(ChatDetail("phi"));
        var command = BuildCommand(catalog, out var ctx);

        await command.ExecuteAsync(ctx, "model phi", CancellationToken.None);

        var error = Assert.Single(((CapturingRenderer)ctx.Renderer).Errors);
        Assert.Contains("not a speech model", error.Message);
    }

    [Fact]
    public async Task ExecuteAsync_ModelWithoutArgument_FiltersSpeechModelsInPicker()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(new[]
        {
            Variant("phi-cpu", "phi", ModelType.Chat),
            Variant("whisper-cpu", "whisper", ModelType.Speech),
        });
        catalog.GetAsync("whisper-cpu", Arg.Any<CancellationToken>()).Returns(SpeechDetail("whisper", cached: true));
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns(Array.Empty<ModelListItem>());
        var prompts = new TestPromptService();
        prompts.EnqueueSelect(new ModelCommandTree.VariantPickerEntry(
            Variant("whisper-cpu", "whisper", ModelType.Speech),
            ModelCommandTree.PickerStatus.Available,
            new ModelCommandTree.VariantPickerLayout(20, 20)));

        var command = BuildCommand(catalog, out var ctx, prompts);

        await command.ExecuteAsync(ctx, "model", CancellationToken.None);

        await catalog.Received(1).ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>());
        Assert.Contains("Voice model set to whisper.", ((CapturingRenderer)ctx.Renderer).Infos);
    }

    [Fact]
    public async Task ExecuteAsync_ModelsSubcommand_IsNotHandled()
    {
        var command = BuildCommand(Substitute.For<IModelCatalogService>(), out var ctx);

        await command.ExecuteAsync(ctx, "models", CancellationToken.None);

        var error = Assert.Single(((CapturingRenderer)ctx.Renderer).Errors);
        Assert.Contains("Unknown /voice command 'models'.", error.Message);
    }

    [Fact]
    public async Task ExecuteAsync_Add_RendersFileInputUnsupported()
    {
        var command = BuildCommand(Substitute.For<IModelCatalogService>(), out var ctx);

        await command.ExecuteAsync(ctx, "add sample.wav", CancellationToken.None);

        var error = Assert.Single(((CapturingRenderer)ctx.Renderer).Errors);
        Assert.Contains("Audio file input is not supported", error.Message);
    }

    [Fact]
    public async Task ExecuteAsync_LanguageAuto_ClearsLanguageHint()
    {
        var command = BuildCommand(Substitute.For<IModelCatalogService>(), out var ctx);

        await command.ExecuteAsync(ctx, "language en", CancellationToken.None);
        await command.ExecuteAsync(ctx, "language auto", CancellationToken.None);

        Assert.Contains("Voice language hint cleared.", ((CapturingRenderer)ctx.Renderer).Infos);
    }

    [Fact]
    public async Task ExecuteAsync_OnAndOff_TogglesPersistentVoiceMode()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("whisper", Arg.Any<CancellationToken>()).Returns(SpeechDetail("whisper", cached: true));
        var command = BuildCommand(catalog, out var ctx);
        await command.ExecuteAsync(ctx, "model whisper", CancellationToken.None);

        await command.ExecuteAsync(ctx, "on", CancellationToken.None);
        await command.ExecuteAsync(ctx, "status", CancellationToken.None);
        await command.ExecuteAsync(ctx, "off", CancellationToken.None);
        await command.ExecuteAsync(ctx, "status", CancellationToken.None);

        var infos = ((CapturingRenderer)ctx.Renderer).Infos;
        Assert.Contains(infos, i => i.Contains("Voice mode on.", StringComparison.Ordinal));
        Assert.Contains(infos, i => i.Contains("Voice mode: on", StringComparison.Ordinal));
        Assert.Contains(infos, i => i.Contains("Voice mode off.", StringComparison.Ordinal));
        Assert.Contains(infos, i => i.Contains("Voice mode: off", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_NoArgument_EnablesVoiceMode()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.GetAsync("whisper", Arg.Any<CancellationToken>()).Returns(SpeechDetail("whisper", cached: true));
        var command = BuildCommand(catalog, out var ctx);
        await command.ExecuteAsync(ctx, "model whisper", CancellationToken.None);

        var result = await command.ExecuteAsync(ctx, string.Empty, CancellationToken.None);

        Assert.Equal(SlashResultKind.Continue, result.Kind);
        Assert.Contains(((CapturingRenderer)ctx.Renderer).Infos,
            i => i.Contains("Voice mode on.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_Help_ListsAllVoiceCommands()
    {
        var command = BuildCommand(Substitute.For<IModelCatalogService>(), out var ctx);

        await command.ExecuteAsync(ctx, "help", CancellationToken.None);

        Assert.Equal(7, Assert.Single(((CapturingRenderer)ctx.Renderer).TableRowCounts));
    }

    private static VoiceSlashCommand BuildCommand(
        IModelCatalogService catalog,
        out ChatSessionContext context,
        IPromptService? prompts = null,
        Func<ModelDetail, CancellationToken, Task>? ensureLoaded = null,
        IAudioService? audio = null,
        IKeyEventReader? keyReader = null)
    {
        var renderer = new CapturingRenderer();
        var router = new SlashCommandRouter();
        context = new ChatSessionContext(
            new ChatConversation(),
            renderer,
            new SlashCommandRouterTests.TestMarkdownRenderer(),
            router,
            ChatDetail("chat"));

        var transcribeRenderer = new CapturingTranscribeRenderer();
        var dictation = new DictateOnceService(
            audio ?? new FakeAudioService(),
            new NullMicrophoneCapture(),
            transcribeRenderer,
            keyReader ?? new ScriptedKeyEventReader(supportsKeyUp: true));

        var state = new ChatVoiceSessionState(
            catalog,
            prompts ?? new TestPromptService(),
            OutputMode.Text,
            ensureLoaded ?? ((_, _) => Task.CompletedTask),
            dictation);
        return new VoiceSlashCommand(state);
    }

    private static ModelDetail SpeechDetail(string alias, bool cached) => new()
    {
        Alias = alias,
        Id = alias + "-id",
        DisplayName = alias,
        Type = ModelType.Speech,
        Device = DeviceKind.Cpu,
        Cached = cached,
    };

    private static ModelDetail ChatDetail(string alias) => new()
    {
        Alias = alias,
        Id = alias + "-id",
        DisplayName = alias,
        Type = ModelType.Chat,
        Device = DeviceKind.Cpu,
    };

    private static ModelVariantRow Variant(string id, string alias, ModelType type) => new()
    {
        Alias = alias,
        VariantId = id,
        VariantName = id,
        Type = type,
        Device = DeviceKind.Cpu,
    };

    private sealed class NullMicrophoneCapture : IMicrophoneCapture
    {
        public bool IsSupported => true;

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> StartAsync(
            MicrophoneCaptureFormat format,
            int chunkMilliseconds,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
            yield break;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
