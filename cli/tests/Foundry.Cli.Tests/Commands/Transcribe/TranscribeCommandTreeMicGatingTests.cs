// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Transcribe;
using Foundry.Cli.Commands.Transcribe.Slash;

namespace Foundry.Cli.Tests.Commands.Transcribe;

/// <summary>
/// Gating tests for the transcribe slash-command registry. Microphone
/// capture is Windows-only; on every other build the registry must not
/// advertise <c>/record</c> or <c>/stop</c> so the user never sees a
/// command they can't run.
/// </summary>
[Trait("Category", "Unit")]
public class TranscribeCommandTreeMicGatingTests
{
    [Fact]
    public void BuildSlashCommandRouter_MicUnsupported_DoesNotRegisterRecordOrStop()
    {
        var router = TranscribeCommandTree.BuildSlashCommandRouter(micSupported: false);

        Assert.DoesNotContain(router.Commands, c =>
            string.Equals(c.Name, "record", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(router.Commands, c =>
            string.Equals(c.Name, "stop", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task BuildSlashCommandRouter_MicUnsupported_DispatchReportsUnknownCommand()
    {
        var router = TranscribeCommandTree.BuildSlashCommandRouter(micSupported: false);
        var ctx = BuildSessionContext(router);

        var renderer = (CapturingTranscribeRenderer)ctx.StatusRenderer;

        _ = await router.DispatchAsync("/record", ctx, CancellationToken.None);
        _ = await router.DispatchAsync("/stop", ctx, CancellationToken.None);

        Assert.Equal(2, renderer.Errors.Count);
        Assert.All(renderer.Errors, e =>
            Assert.Contains("Unknown slash command", e.Message, StringComparison.Ordinal));
    }

    [Fact]
    public void BuildSlashCommandRouter_MicSupported_RegistersRecordAndStop()
    {
        var router = TranscribeCommandTree.BuildSlashCommandRouter(micSupported: true);

        Assert.Contains(router.Commands, c =>
            string.Equals(c.Name, "record", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(router.Commands, c =>
            string.Equals(c.Name, "stop", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void InputPlaceholder_MicUnsupported_PointsToFileFallback()
    {
        Assert.Equal(
            TranscribeInputUx.FileOnlyPlaceholder,
            TranscribeInputUx.PlaceholderFor(spaceHoldSupported: true, micSupported: false));
        Assert.Equal(
            TranscribeInputUx.FileOnlyPlaceholder,
            TranscribeInputUx.PlaceholderFor(spaceHoldSupported: false, micSupported: false));
    }

    [Fact]
    public void BuildSlashCommandRouter_LiveSupported_DoesNotRegisterAdd()
    {
        // Live-streaming models (e.g. nemotron-speech-streaming) cannot
        // transcribe files, so `/add <path>` would always fail. Hide it
        // from the registry so the user never sees a command they can't run.
        var router = TranscribeCommandTree.BuildSlashCommandRouter(liveSupported: true);

        Assert.DoesNotContain(router.Commands, c =>
            string.Equals(c.Name, "add", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BuildSlashCommandRouter_LiveNotSupported_RegistersAdd()
    {
        // File-mode models (whisper et al) are the historical default — keep
        // /add available so /help still surfaces it.
        var router = TranscribeCommandTree.BuildSlashCommandRouter(liveSupported: false);

        Assert.Contains(router.Commands, c =>
            string.Equals(c.Name, "add", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task BuildSlashCommandRouter_LiveSupported_DispatchReportsUnknownCommand()
    {
        var router = TranscribeCommandTree.BuildSlashCommandRouter(liveSupported: true);
        var ctx = BuildSessionContext(router);
        var renderer = (CapturingTranscribeRenderer)ctx.StatusRenderer;

        _ = await router.DispatchAsync("/add some.wav", ctx, CancellationToken.None);

        Assert.Single(renderer.Errors);
        Assert.Contains("Unknown slash command", renderer.Errors[0].Message, StringComparison.Ordinal);
    }

    private static TranscribeSessionContext BuildSessionContext(TranscribeSlashCommandRouter router)
    {
        var renderer = new CapturingTranscribeRenderer();
        var audio = new FakeAudioService();
        var detail = new Foundry.Core.Sdk.Dtos.ModelDetail
        {
            Alias = "whisper",
            Id = "whisper-cpu",
            DisplayName = "Whisper",
            Type = Foundry.Core.Sdk.Dtos.ModelType.Speech,
        };
        var controller = new RecordingController();
        return new TranscribeSessionContext(
            detail, audio, renderer, renderer, router, controller, micSupported: false);
    }
}
