// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Chat;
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

namespace Foundry.Cli.Tests.Commands.Chat.Slash;

[Trait("Category", "Unit")]
public class HelpSlashCommandTests
{
    [Fact]
    public async Task Help_AllRegisteredCommands_RendersExactUsageAliasesAndDescriptions()
    {
        var router = ChatCommandTree.BuildSlashCommandRouter(
            voice: BuildVoiceState(),
            modelType: ModelType.Multimodal);
        var (context, renderer) = BuildContext(router);

        await router.DispatchAsync("/help", context, CancellationToken.None);

        var rows = Assert.Single(renderer.Tables)
            .Select(row => (Command: row["Command"], Description: row["Description"]));
        Assert.Equal(new[] {
            ("/help (alias /?)", "Show available slash commands."),
            ("/exit (alias /quit)", "Leave the chat session."),
            ("/clear", "Clear the conversation history (keeps the system prompt)."),
            ("/history", "Show the conversation history."),
            ("/copy", "Copy the previous assistant response to the clipboard."),
            ("/add <file>", "Append the contents of <file> as a user message."),
            ("/image <path>", "Attach a local image (PNG, JPEG, WEBP) to the next user turn."),
            ("/context [details]", "Show estimated context; add 'details' for usage, timing, and per-message data."),
            ("/system <prompt>", "Set system prompt and reset chat; bare /system clears both."),
            ("/temperature [<0.0-1.0>|default] (alias /temp)", "Show or set the sampling temperature ([0.0, 1.0]; 'default' to clear)."),
            ("/max-tokens [<positive integer>|default]", "Show or set the per-turn token cap (positive integer; 'default' to clear)."),
            ("/voice [on|off|status|help|model [<speech-model>]|language <code|auto>]", "Speak a prompt with press-and-hold Space.") }, rows);
    }

    [Fact]
    public async Task Help_CustomCommandUsage_RendersGenericallyWithoutChangingDispatchParsing()
    {
        var command = new RecordingUsageCommand();
        var router = new SlashCommandRouter()
            .Register(new HelpSlashCommand())
            .Register(command);
        var (context, renderer) = BuildContext(router);

        await router.DispatchAsync("/rec value with spaces", context, CancellationToken.None);
        await router.DispatchAsync("/r alias value", context, CancellationToken.None);
        await router.DispatchAsync("/help", context, CancellationToken.None);

        Assert.Equal(new[] { "value with spaces", "alias value" }, command.Arguments);
        Assert.Equal(
            new Dictionary<string, string>
            {
                ["Command"] = "/rec <payload> (alias /r)",
                ["Description"] = "Record a payload.",
            }, Assert.Single(renderer.Tables)[1]);
    }

    private static (ChatSessionContext Context, CapturingRenderer Renderer) BuildContext(
        SlashCommandRouter router)
    {
        var renderer = new CapturingRenderer();
        var context = new ChatSessionContext(
            new ChatConversation(),
            renderer,
            new SlashCommandRouterTests.TestMarkdownRenderer(),
            router,
            new ModelDetail
            {
                Alias = "alpha",
                Id = "alpha-cpu",
                DisplayName = "Alpha",
                Type = ModelType.Multimodal,
            });
        return (context, renderer);
    }

    private static ChatVoiceSessionState BuildVoiceState()
    {
        var microphone = Substitute.For<IMicrophoneCapture>();
        microphone.IsSupported.Returns(false);
        var dictation = new DictateOnceService(
            new FakeAudioService(),
            microphone,
            new CapturingTranscribeRenderer(),
            new ScriptedKeyEventReader(supportsKeyUp: true));

        return new ChatVoiceSessionState(
            Substitute.For<IModelCatalogService>(),
            new TestPromptService(),
            OutputMode.Text,
            static (_, _) => Task.CompletedTask,
            dictation);
    }

    private sealed class RecordingUsageCommand : IChatSlashCommand
    {
        public string Name => "rec";
        public string Usage { get; } = "/rec <payload>";
        public IReadOnlyList<string> Aliases => new[] { "r" };
        public string Description => "Record a payload.";
        public List<string> Arguments { get; } = new();

        public Task<SlashResult> ExecuteAsync(
            ChatSessionContext context,
            string argument,
            CancellationToken cancellationToken)
        {
            Arguments.Add(argument);
            return Task.FromResult(SlashResult.Continue);
        }
    }
}
