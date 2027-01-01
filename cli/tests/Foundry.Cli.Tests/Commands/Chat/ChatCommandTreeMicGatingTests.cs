// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat;
using Foundry.Cli.Commands.Chat.Input;
using Foundry.Cli.Commands.Chat.Slash;
using Foundry.Cli.Commands.Transcribe;
using Foundry.Cli.Commands.Transcribe.Input;
using Foundry.Cli.Tests.Commands.Transcribe;
using Foundry.Core.Output;
using Foundry.Core.Platform.Audio;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using NSubstitute;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Chat;

/// <summary>
/// Gating tests for the chat-side voice/microphone wiring. Mic capture is
/// Windows-only; on every other build the chat session must construct a
/// null voice state so <c>/voice</c> is never registered in the slash
/// router and the press-and-hold prompt is never shown.
/// </summary>
[Trait("Category", "Unit")]
public class ChatCommandTreeMicGatingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChatSession_DisposesKeyReaderOnExitOrFailure(bool fails)
    {
        var keys = new ScriptedKeyEventReader(supportsKeyUp: false);
        var input = Substitute.For<IChatInputReader>();
        input.ReadAsync(Arg.Any<CancellationToken>()).Returns(_ =>
            fails ? Task.FromException<string?>(new IOException("input failed")) : Task.FromResult<string?>(null));
        var chat = Substitute.For<IChatService>();
        chat.CreateSessionAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Substitute.For<IChatSession>());
        var services = new ServiceCollection();
        services.AddSingleton(chat);
        services.AddSingleton(Substitute.For<IModelCatalogService>());
        services.AddSingleton(Substitute.For<IResponsesService>());
        services.AddSingleton(Substitute.For<IAudioService>());
        services.AddSingleton(Substitute.For<IMicrophoneCapture>());
        services.AddSingleton(Substitute.For<IOutputRenderer>());
        services.AddSingleton<IPromptService>(new TestPromptService());
        services.AddSingleton<IAnsiConsole>(new TestConsole());
        services.AddSingleton<IKeyEventReader>(keys);
        services.AddSingleton(input);
        await using var sp = services.BuildServiceProvider();
        var model = new ModelDetail
        {
            Alias = "test",
            Id = "test-id",
            DisplayName = "Test",
            Type = ModelType.Chat,
            Cached = true,
        };

        var run = () => ChatCommandTree.RunChatSessionAsync(
            sp, model, OutputMode.Text, null, false, null, null, null, CancellationToken.None);
        if (fails)
        {
            await Assert.ThrowsAsync<IOException>(run);
        }
        else
        {
            Assert.Equal(0, await run());
        }

        Assert.Equal(1, keys.DisposeCalls);
    }

    [Fact]
    public void CreateVoiceStateIfSupported_ReturnsNull_WhenMicUnsupported()
    {
        var mic = Substitute.For<IMicrophoneCapture>();
        mic.IsSupported.Returns(false);

        var voice = ChatCommandTree.CreateVoiceStateIfSupported(
            mic,
            Substitute.For<IModelCatalogService>(),
            new TestPromptService(),
            OutputMode.Text,
            static (_, _) => Task.CompletedTask,
            BuildDictation());

        Assert.Null(voice);
    }

    [Fact]
    public void CreateVoiceStateIfSupported_ReturnsState_WhenMicSupported()
    {
        var mic = Substitute.For<IMicrophoneCapture>();
        mic.IsSupported.Returns(true);

        var voice = ChatCommandTree.CreateVoiceStateIfSupported(
            mic,
            Substitute.For<IModelCatalogService>(),
            new TestPromptService(),
            OutputMode.Text,
            static (_, _) => Task.CompletedTask,
            BuildDictation());

        Assert.NotNull(voice);
    }

    [Fact]
    public void BuildSlashCommandRouter_WithNullVoice_DoesNotRegisterVoiceCommand()
    {
        var router = ChatCommandTree.BuildSlashCommandRouter(voice: null);

        Assert.DoesNotContain(router.Commands, c =>
            string.Equals(c.Name, "voice", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BuildSlashCommandRouter_WithVoice_RegistersVoiceCommand()
    {
        var voice = new ChatVoiceSessionState(
            Substitute.For<IModelCatalogService>(),
            new TestPromptService(),
            OutputMode.Text,
            static (_, _) => Task.CompletedTask,
            BuildDictation());

        var router = ChatCommandTree.BuildSlashCommandRouter(voice: voice);

        Assert.Contains(router.Commands, c =>
            string.Equals(c.Name, "voice", StringComparison.OrdinalIgnoreCase));
    }

    private static DictateOnceService BuildDictation()
    {
        var mic = Substitute.For<IMicrophoneCapture>();
        mic.IsSupported.Returns(false);
        return new DictateOnceService(
            new FakeAudioService(),
            mic,
            new CapturingTranscribeRenderer(),
            new ScriptedKeyEventReader(supportsKeyUp: true));
    }
}
