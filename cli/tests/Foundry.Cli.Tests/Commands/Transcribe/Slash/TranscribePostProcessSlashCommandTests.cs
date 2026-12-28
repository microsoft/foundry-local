// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Models;
using Foundry.Cli.Commands.Transcribe;
using Foundry.Cli.Commands.Transcribe.Slash;
using Foundry.Core.Errors;
using Foundry.Core.Platform;
using Foundry.Core.Prompts;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using NSubstitute;
using Spectre.Console;
using Spectre.Console.Testing;

namespace Foundry.Cli.Tests.Commands.Transcribe.Slash;

[Trait("Category", "Unit")]
public class TranscribePostProcessSlashCommandTests
{
    [Fact]
    public async Task Summarize_StreamsResponseAndCapturesIntoLastModelOutput()
    {
        var ctx = BuildContext(out var renderer, out var chat, out var ansi);
        ctx.Renderer.RenderTranscribedLine("Meeting notes about Q1 launch.");
        chat.Session.EnqueueResponse("Summary: ", "Q1 launch.");

        var result = await ctx.SlashCommands.DispatchAsync("/summarize", ctx, CancellationToken.None);

        Assert.Equal(TranscribeSlashResult.Continue, result);
        Assert.Equal("Summary: Q1 launch.", ctx.LastModelOutput);
        // Streaming wrote each token to the AnsiConsole.
        Assert.Contains("Summary:", ansi.Output);
        Assert.Contains("Q1 launch.", ansi.Output);
        // Wire messages: system prompt + user (instruction + transcript).
        var messages = Assert.Single(chat.Session.Calls);
        Assert.Equal(2, messages.Count);
        Assert.Equal(ChatRole.System, messages[0].Role);
        Assert.Equal(ChatRole.User, messages[1].Role);
        Assert.Contains("Meeting notes about Q1 launch.", messages[1].Content);
        Assert.Equal(1, chat.Session.Disposes);
    }

    [Fact]
    public async Task Summarize_NoTranscript_RendersError()
    {
        var ctx = BuildContext(out var renderer, out _, out _);
        var ex = await Assert.ThrowsAsync<FoundryException>(
            () => ctx.SlashCommands.DispatchAsync("/summarize", ctx, CancellationToken.None));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("transcript", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Summarize_NoTranscript_WhenMicUnsupported_HintOnlyMentionsFileFallback()
    {
        var ctx = BuildContext(out _, out _, out _, micSupported: false);

        var ex = await Assert.ThrowsAsync<FoundryException>(
            () => ctx.SlashCommands.DispatchAsync("/summarize", ctx, CancellationToken.None));

        Assert.Equal(TranscribeInputUx.FileOnlyHint, ex.Hint);
        Assert.DoesNotContain("/record", ex.Hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Space", ex.Hint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Summarize_WhileRecording_RefusesWithHint()
    {
        var ctx = BuildContext(out _, out _, out _);
        ctx.Renderer.RenderTranscribedLine("partial");
        ctx.Controller.OnSlashRecord(); // -> Recording
        var ex = await Assert.ThrowsAsync<FoundryException>(
            () => ctx.SlashCommands.DispatchAsync("/summarize", ctx, CancellationToken.None));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("recording", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Ask_NoArgument_Throws()
    {
        var ctx = BuildContext(out _, out _, out _);
        ctx.Renderer.RenderTranscribedLine("anything");
        var ex = await Assert.ThrowsAsync<FoundryException>(
            () => ctx.SlashCommands.DispatchAsync("/ask", ctx, CancellationToken.None));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("Usage", ex.Message);
    }

    [Fact]
    public async Task Ask_ForwardsInstructionInUserMessage()
    {
        var ctx = BuildContext(out _, out var chat, out _);
        ctx.Renderer.RenderTranscribedLine("hello world");
        chat.Session.EnqueueResponse("bonjour le monde");

        await ctx.SlashCommands.DispatchAsync("/ask Translate to French.", ctx, CancellationToken.None);

        Assert.Equal("bonjour le monde", ctx.LastModelOutput);
        var messages = Assert.Single(chat.Session.Calls);
        Assert.Contains("Translate to French.", messages[1].Content);
        Assert.Contains("hello world", messages[1].Content);
    }

    [Fact]
    public async Task Ask_DaemonFailure_RendersErrorAndKeepsSession()
    {
        var ctx = BuildContext(out var renderer, out var chat, out _);
        ctx.Renderer.RenderTranscribedLine("transcript");
        chat.Session.EnqueueFailure(new FoundryException(ErrorCode.ServerError, "daemon down"));

        var result = await ctx.SlashCommands.DispatchAsync("/ask refine it", ctx, CancellationToken.None);

        Assert.Equal(TranscribeSlashResult.Continue, result);
        var ex = Assert.Single(renderer.Errors);
        Assert.Equal(ErrorCode.ServerError, ex.ErrorCode);
        Assert.Null(ctx.LastModelOutput);
    }

    [Fact]
    public async Task Ask_UnexpectedFailure_IsClassifiedAsInternalError()
    {
        var ctx = BuildContext(out var renderer, out var chat, out _);
        ctx.Renderer.RenderTranscribedLine("transcript");
        chat.Session.EnqueueFailure(new InvalidOperationException("boom"));

        var result = await ctx.SlashCommands.DispatchAsync("/ask refine it", ctx, CancellationToken.None);

        Assert.Equal(TranscribeSlashResult.Continue, result);
        var ex = Assert.Single(renderer.Errors);
        Assert.Equal(ErrorCode.InternalError, ex.ErrorCode);
        Assert.Equal("An internal error occurred.", ex.Message);
    }

    [Theory]
    [InlineData("The local chat server returned an invalid terminal response.")]
    [InlineData("The local chat server ended the generation stream without a terminal response.")]
    public async Task Ask_TerminalProtocolFailureAfterPartialOutput_DoesNotCommitLastModelOutput(
        string message)
    {
        var ctx = BuildContext(out var renderer, out var chat, out var ansi);
        ctx.Renderer.RenderTranscribedLine("transcript");
        chat.Session.EnqueueResponseThenFailure(new ServerException(message), "partial");

        var result = await ctx.SlashCommands.DispatchAsync(
            "/ask refine it",
            ctx,
            CancellationToken.None);

        Assert.Equal(TranscribeSlashResult.Continue, result);
        Assert.Contains("partial", ansi.Output);
        Assert.Null(ctx.LastModelOutput);
        Assert.Null(ctx.LastModelOutputSourceTranscript);
        var exception = Assert.Single(renderer.Errors);
        Assert.IsType<ServerException>(exception);
        Assert.Equal(message, exception.Message);
    }

    [Theory]
    [InlineData("/ask refine it")]
    [InlineData("/summarize")]
    public async Task PostProcess_WhitespaceLengthRendersLimitAndAcceptsNextCommand(
        string command)
    {
        var ctx = BuildContext(out var renderer, out var chat, out _);
        ctx.Renderer.RenderTranscribedLine("transcript");
        chat.Session.EnqueueResponseWithFinishReason("length", " \r\n");
        chat.Session.EnqueueResponse("recovered");

        var first = await ctx.SlashCommands.DispatchAsync(
            command,
            ctx,
            CancellationToken.None);

        Assert.Equal(TranscribeSlashResult.Continue, first);
        Assert.Null(ctx.LastModelOutput);
        Assert.Null(ctx.LastModelOutputSourceTranscript);
        var error = Assert.Single(renderer.Errors);
        Assert.Equal(ErrorCode.GenerationLimit, error.ErrorCode);
        Assert.Equal("Increase --max-tokens and try again.", error.Hint);

        var second = await ctx.SlashCommands.DispatchAsync(
            command,
            ctx,
            CancellationToken.None);

        Assert.Equal(TranscribeSlashResult.Continue, second);
        Assert.Equal("recovered", ctx.LastModelOutput);
        Assert.Equal(2, chat.Session.Calls.Count);
    }

    [Fact]
    public async Task Copy_NoOutputAndNoTranscript_RendersError()
    {
        var ctx = BuildContext(out var renderer, out _, out _);
        await ctx.SlashCommands.DispatchAsync("/copy", ctx, CancellationToken.None);
        var ex = Assert.Single(renderer.Errors);
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("Nothing to copy", ex.Message);
    }

    [Fact]
    public async Task Copy_FallsBackToTranscriptWhenNoModelOutput()
    {
        var copied = new List<string>();
        var ctx = BuildContext(out var renderer, out _, out _, copyToClipboard: copied.Add);
        ctx.Renderer.RenderTranscribedLine("the transcript");

        await ctx.SlashCommands.DispatchAsync("/copy", ctx, CancellationToken.None);

        var line = Assert.Single(copied);
        Assert.Equal("the transcript", line);
        Assert.Contains(renderer.Successes, m => m.Contains("transcript", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Copy_PrefersModelOutputOverTranscript()
    {
        var copied = new List<string>();
        var ctx = BuildContext(out var renderer, out _, out _, copyToClipboard: copied.Add);
        ctx.Renderer.RenderTranscribedLine("the transcript");
        ctx.SetLastModelOutput("the summary", "the transcript");

        await ctx.SlashCommands.DispatchAsync("/copy", ctx, CancellationToken.None);

        var line = Assert.Single(copied);
        Assert.Equal("the summary", line);
        Assert.Contains(renderer.Successes, m => m.Contains("model output", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Copy_FallsBackToNewTranscriptWhenModelOutputIsStale()
    {
        var copied = new List<string>();
        var ctx = BuildContext(out var renderer, out _, out _, copyToClipboard: copied.Add);
        ctx.Renderer.RenderTranscribedLine("first transcript");
        ctx.SetLastModelOutput("summary of first", "first transcript");
        ctx.Renderer.RenderTranscribedLine("second transcript");

        await ctx.SlashCommands.DispatchAsync("/copy", ctx, CancellationToken.None);

        var line = Assert.Single(copied);
        Assert.Equal("second transcript", line);
        Assert.Contains(renderer.Successes, m => m.Contains("transcript", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Clear_RemovesStaleModelOutput()
    {
        var copied = new List<string>();
        var ctx = BuildContext(out _, out _, out _, copyToClipboard: copied.Add);
        ctx.Renderer.RenderTranscribedLine("transcript");
        ctx.SetLastModelOutput("summary", "transcript");

        await ctx.SlashCommands.DispatchAsync("/clear", ctx, CancellationToken.None);
        await ctx.SlashCommands.DispatchAsync("/copy", ctx, CancellationToken.None);

        Assert.Empty(copied);
        Assert.Null(ctx.LastModelOutput);
        Assert.Null(ctx.LastModelOutputSourceTranscript);
    }

    [Fact]
    public async Task Copy_NoClipboardSupport_RendersError()
    {
        var ctx = BuildContext(out var renderer, out _, out _, copyToClipboard: null);
        ctx.Renderer.RenderTranscribedLine("the transcript");

        await ctx.SlashCommands.DispatchAsync("/copy", ctx, CancellationToken.None);
        var ex = Assert.Single(renderer.Errors);
        Assert.Contains("Clipboard", ex.Message);
    }

    [Fact]
    public async Task Copy_WhenClipboardThrowsPlatformNotSupported_RendersUniformEnvelope()
    {
        var ctx = BuildContext(
            out var renderer,
            out _,
            out _,
            copyToClipboard: _ => throw new PlatformNotSupportedException("No clipboard helper found."));
        ctx.Renderer.RenderTranscribedLine("the transcript");

        await ctx.SlashCommands.DispatchAsync("/copy", ctx, CancellationToken.None);

        var error = Assert.Single(renderer.Errors);
        Assert.Equal(ErrorCode.InvalidArgument, error.ErrorCode);
        Assert.Equal(ClipboardErrors.UnavailableMessage, error.Message);
        Assert.Equal(ClipboardErrors.BuildHint(), error.Hint);
        Assert.IsType<PlatformNotSupportedException>(error.InnerException);
    }

    [Fact]
    public async Task Summarize_ReusesCachedChatModelAcrossCalls()
    {
        var ctx = BuildContext(out _, out var chat, out _);
        ctx.Renderer.RenderTranscribedLine("first");
        chat.Session.EnqueueResponse("one");
        await ctx.SlashCommands.DispatchAsync("/summarize", ctx, CancellationToken.None);

        ctx.Renderer.RenderTranscribedLine("second");
        chat.Session.EnqueueResponse("two");
        await ctx.SlashCommands.DispatchAsync("/summarize", ctx, CancellationToken.None);

        // Two chat sessions opened against the cached model id.
        Assert.Equal(2, chat.CreateSessionCalls.Count);
        Assert.Equal(chat.CreateSessionCalls[0], chat.CreateSessionCalls[1]);
    }

    [Fact]
    public async Task Summarize_FirstUse_PicksLoadsAndCachesChatModel()
    {
        var pickedRow = Variant("phi-4-cpu", "phi-4", ModelType.Chat);
        var prompt = new CapturingVariantPromptService(pickedRow.VariantId);

        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>())
            .Returns(new[]
            {
                Variant("embed-cpu", "embed", ModelType.Embedding),
                Variant("unknown-cpu", "unknown", ModelType.Unknown),
                Variant("whisper-cpu", "whisper", ModelType.Speech),
                pickedRow,
                Variant("vision-cpu", "vision", ModelType.Multimodal),
            });
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>())
            .Returns(Array.Empty<ModelListItem>());
        var detail = new ModelDetail
        {
            Alias = "phi-4",
            Id = "phi-4-cpu",
            DisplayName = "Phi-4",
            Type = ModelType.Chat,
        };
        catalog.GetAsync("phi-4-cpu", Arg.Any<CancellationToken>())
            .Returns(detail);

        var ensured = new List<string>();
        var ctx = BuildContext(
            out _,
            out var chat,
            out _,
            catalog: catalog,
            prompts: prompt,
            preseedChatModel: false,
            ensureModelLoadedAsync: (model, ct) =>
            {
                ensured.Add(model.Id);
                return Task.CompletedTask;
            });
        ctx.Renderer.RenderTranscribedLine("transcript");
        chat.Session.EnqueueResponse("summary");

        await ctx.SlashCommands.DispatchAsync("/summarize", ctx, CancellationToken.None);

        Assert.Equal(detail, ctx.PostProcessChatModel);
        Assert.Equal(new[] { "phi-4-cpu" }, ensured);
        Assert.Equal(new[] { "Select a chat model for post-processing:" }, prompt.PromptsAsked);
        Assert.Equal(new[] { ModelType.Chat, ModelType.Multimodal }, prompt.OfferedTypes);
        var call = Assert.Single(chat.CreateSessionCalls);
        Assert.Equal("phi-4-cpu", call);
    }

    [Fact]
    public async Task Summarize_RegistersPerTurnCancellationAndDisposesRegistration()
    {
        var registered = 0;
        var disposed = 0;
        var ctx = BuildContext(
            out _,
            out var chat,
            out _,
            registerPerTurnCancellation: cts =>
            {
                registered++;
                return new DelegateDisposable(() => disposed++);
            });
        ctx.Renderer.RenderTranscribedLine("transcript");
        chat.Session.EnqueueResponse("summary");

        await ctx.SlashCommands.DispatchAsync("/summarize", ctx, CancellationToken.None);

        Assert.Equal(1, registered);
        Assert.Equal(1, disposed);
    }

    private static TranscribeSessionContext BuildContext(
        out CapturingTranscribeRenderer renderer,
        out FakeChatService chat,
        out TestConsole ansi,
        Action<string>? copyToClipboard = null,
        IModelCatalogService? catalog = null,
        IPromptService? prompts = null,
        bool preseedChatModel = true,
        Func<ModelDetail, CancellationToken, Task>? ensureModelLoadedAsync = null,
        Func<CancellationTokenSource, IDisposable>? registerPerTurnCancellation = null,
        bool micSupported = true)
    {
        renderer = new CapturingTranscribeRenderer();
        chat = new FakeChatService();
        ansi = new TestConsole();

        var router = new TranscribeSlashCommandRouter()
            .Register(new ClearSlashCommand())
            .Register(new SummarizeSlashCommand())
            .Register(new AskSlashCommand())
            .Register(new CopySlashCommand(copyToClipboard));

        var speechModel = new ModelDetail
        {
            Alias = "whisper",
            Id = "whisper-cpu",
            DisplayName = "Whisper",
            Type = ModelType.Speech,
        };
        var chatModel = new ModelDetail
        {
            Alias = "phi-4",
            Id = "phi-4-cpu",
            DisplayName = "Phi-4",
            Type = ModelType.Chat,
        };

        // Picker is bypassed by pre-seeding PostProcessChatModel; the
        // catalog/prompts substitutes in the bundle are never invoked.
        var postProcess = new TranscribePostProcessServices(
            catalog ?? Substitute.For<IModelCatalogService>(),
            prompts ?? Substitute.For<IPromptService>(),
            chat,
            ansi,
            ensureModelLoadedAsync ?? ((model, ct) => Task.CompletedTask),
            registerPerTurnCancellation ?? (_ => new DelegateDisposable(() => { })));

        var ctx = new TranscribeSessionContext(
            speechModel,
            new FakeAudioService(),
            renderer,
            renderer,
            router,
            new RecordingController(),
            language: null,
            postProcess: postProcess,
            micSupported: micSupported);
        if (preseedChatModel)
        {
            ctx.PostProcessChatModel = chatModel;
        }
        return ctx;
    }

    private static ModelVariantRow Variant(string id, string alias, ModelType type) => new()
    {
        Alias = alias,
        VariantId = id,
        VariantName = id,
        Type = type,
        Device = DeviceKind.Cpu,
    };

    private sealed class DelegateDisposable : IDisposable
    {
        private readonly Action _dispose;
        public DelegateDisposable(Action dispose) => _dispose = dispose;
        public void Dispose() => _dispose();
    }

    private sealed class CapturingVariantPromptService : IPromptService
    {
        private readonly string _variantIdToPick;
        private readonly List<string> _promptsAsked = new();
        private readonly List<ModelType> _offeredTypes = new();

        public CapturingVariantPromptService(string variantIdToPick)
        {
            _variantIdToPick = variantIdToPick;
        }

        public IReadOnlyList<string> PromptsAsked => _promptsAsked;
        public IReadOnlyList<ModelType> OfferedTypes => _offeredTypes;

        public Task<T> SelectAsync<T>(
            string title,
            IEnumerable<T> choices,
            CancellationToken cancellationToken = default)
            where T : notnull
        {
            _promptsAsked.Add(title);
            var entries = choices
                .Cast<ModelCommandTree.VariantPickerEntry>()
                .ToArray();
            _offeredTypes.AddRange(entries.Select(e => e.Row.Type));
            var picked = entries.Single(e => e.Row.VariantId == _variantIdToPick);
            return Task.FromResult((T)(object)picked);
        }

        public Task<bool> ConfirmAsync(string question, CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();

        public Task<string> TextInputAsync(
            string prompt,
            string? placeholder = null,
            CancellationToken cancellationToken = default) =>
            throw new NotImplementedException();
    }
}
