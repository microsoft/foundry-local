// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Transcribe;
using Foundry.Cli.Commands.Transcribe.Slash;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Cli.Tests.Commands.Transcribe.Slash;

[Trait("Category", "Unit")]
public class TranscribeSlashRouterTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("hello", false)]
    [InlineData("/", true)]
    [InlineData("/help", true)]
    public void IsSlashCommand_DetectsLeadingSlash(string? input, bool expected) =>
        Assert.Equal(expected, TranscribeSlashCommandRouter.IsSlashCommand(input));

    [Fact]
    public async Task UnknownCommand_RendersErrorAndContinues()
    {
        var ctx = BuildContext(out var renderer, out _);
        var result = await ctx.SlashCommands.DispatchAsync("/nope", ctx, CancellationToken.None);
        Assert.Equal(TranscribeSlashResult.Continue, result);
        var ex = Assert.Single(renderer.Errors);
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("/nope", ex.Message);
    }

    [Fact]
    public async Task Help_RendersTableWithEveryRegisteredCommand()
    {
        var ctx = BuildContext(out var renderer, out _);
        await ctx.SlashCommands.DispatchAsync("/help", ctx, CancellationToken.None);
        var rowCount = Assert.Single(renderer.TableRowCounts);
        Assert.Equal(ctx.SlashCommands.Commands.Count, rowCount);
    }

    [Fact]
    public async Task Exit_ReturnsExit()
    {
        var ctx = BuildContext(out _, out _);
        Assert.Equal(TranscribeSlashResult.Exit,
            await ctx.SlashCommands.DispatchAsync("/exit", ctx, CancellationToken.None));
    }

    [Fact]
    public async Task QuitAlias_AlsoExits()
    {
        var ctx = BuildContext(out _, out _);
        Assert.Equal(TranscribeSlashResult.Exit,
            await ctx.SlashCommands.DispatchAsync("/quit", ctx, CancellationToken.None));
    }

    [Fact]
    public async Task Clear_InvokesRendererClear()
    {
        var ctx = BuildContext(out var renderer, out _);
        await ctx.SlashCommands.DispatchAsync("/clear", ctx, CancellationToken.None);
        Assert.Equal(1, renderer.Clears);
        Assert.Single(renderer.Infos);
    }

    [Fact]
    public async Task Add_MissingPath_ThrowsInvalidArgument()
    {
        var ctx = BuildContext(out _, out _, exists: _ => false);
        var ex = await Assert.ThrowsAsync<FoundryException>(
            () => ctx.SlashCommands.DispatchAsync("/add /tmp/missing.wav", ctx, CancellationToken.None));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Contains("missing.wav", ex.Message);
    }

    [Fact]
    public async Task Add_NoArgument_ThrowsInvalidArgument()
    {
        var ctx = BuildContext(out _, out _);
        var ex = await Assert.ThrowsAsync<FoundryException>(
            () => ctx.SlashCommands.DispatchAsync("/add", ctx, CancellationToken.None));
        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
    }

    [Fact]
    public async Task Add_ExistingPath_StreamsEventsAndCallsAudioService()
    {
        var ctx = BuildContext(out var renderer, out var audio, exists: _ => true);
        audio.TranscribeFileResult = new TranscriptionResult { Text = "interim final" };

        await ctx.SlashCommands.DispatchAsync("/add notes.wav", ctx, CancellationToken.None);

        Assert.Single(audio.TranscribeFileCalls);
        Assert.Equal(Path.GetFullPath("notes.wav"), audio.TranscribeFileCalls[0]);
        // The aggregated transcript surfaces as a single line.
        var line = Assert.Single(renderer.TranscribedLines);
        Assert.Equal("interim final", line);
        Assert.Single(renderer.Successes);
    }

    [Fact]
    public async Task Record_FromIdle_TransitionsControllerToRecording()
    {
        var ctx = BuildContext(out var renderer, out _);
        await ctx.SlashCommands.DispatchAsync("/record", ctx, CancellationToken.None);
        Assert.Equal(RecordingState.Recording, ctx.Controller.State);
        // Friendly info ("Recording... type /stop to finish.")
        Assert.Single(renderer.Infos);
    }

    [Fact]
    public async Task Stop_FromRecording_TransitionsToIdle()
    {
        var ctx = BuildContext(out _, out _);
        ctx.Controller.OnSlashRecord();
        await ctx.SlashCommands.DispatchAsync("/stop", ctx, CancellationToken.None);
        Assert.Equal(RecordingState.Idle, ctx.Controller.State);
    }

    [Fact]
    public async Task Record_WhileRecording_FriendlyMessage()
    {
        var ctx = BuildContext(out var renderer, out _);
        ctx.Controller.OnSlashRecord();
        await ctx.SlashCommands.DispatchAsync("/record", ctx, CancellationToken.None);
        // Still recording, info contains "Already recording"
        Assert.Equal(RecordingState.Recording, ctx.Controller.State);
        Assert.Contains(renderer.Infos, s => s.Contains("Already", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Stop_FromIdle_FriendlyMessage()
    {
        var ctx = BuildContext(out var renderer, out _);
        await ctx.SlashCommands.DispatchAsync("/stop", ctx, CancellationToken.None);
        Assert.Equal(RecordingState.Idle, ctx.Controller.State);
        Assert.Contains(renderer.Infos, s => s.Contains("Not currently recording", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task DispatchAsync_AliasIsCaseInsensitive()
    {
        var ctx = BuildContext(out _, out _);
        Assert.Equal(TranscribeSlashResult.Exit,
            await ctx.SlashCommands.DispatchAsync("/EXIT", ctx, CancellationToken.None));
    }

    private static TranscribeSessionContext BuildContext(
        out CapturingTranscribeRenderer renderer,
        out FakeAudioService audio,
        Func<string, bool>? exists = null)
    {
        renderer = new CapturingTranscribeRenderer();
        audio = new FakeAudioService();
        var router = new TranscribeSlashCommandRouter()
            .Register(new HelpSlashCommand())
            .Register(new ExitSlashCommand())
            .Register(new ClearSlashCommand())
            .Register(new AddSlashCommand(exists ?? (_ => false)))
            .Register(new RecordSlashCommand())
            .Register(new StopSlashCommand());

        var detail = new ModelDetail
        {
            Alias = "whisper",
            Id = "whisper-cpu",
            DisplayName = "Whisper",
            Type = ModelType.Speech,
        };
        var controller = new RecordingController();
        return new TranscribeSessionContext(
            detail, audio, renderer, renderer, router, controller);
    }
}
