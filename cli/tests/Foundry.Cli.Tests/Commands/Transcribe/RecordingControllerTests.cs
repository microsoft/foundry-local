// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli.Commands.Transcribe;

namespace Foundry.Cli.Tests.Commands.Transcribe;

[Trait("Category", "Unit")]
public class RecordingControllerTests
{
    [Fact]
    public void OnSpaceDown_FromIdle_Starts()
    {
        var c = new RecordingController();
        Assert.Equal(RecordingAction.StartRecording, c.OnSpaceDown());
        Assert.Equal(RecordingState.Recording, c.State);
    }

    [Fact]
    public void OnSpaceUp_FromRecording_Stops()
    {
        var c = new RecordingController();
        c.OnSpaceDown();
        Assert.Equal(RecordingAction.StopRecording, c.OnSpaceUp());
        Assert.Equal(RecordingState.Idle, c.State);
    }

    [Fact]
    public void OnSpaceDown_FromRecording_NoOp()
    {
        var c = new RecordingController();
        c.OnSpaceDown();
        Assert.Equal(RecordingAction.None, c.OnSpaceDown());
        Assert.Equal(RecordingState.Recording, c.State);
    }

    [Fact]
    public void OnSpaceUp_FromIdle_NoOp()
    {
        var c = new RecordingController();
        Assert.Equal(RecordingAction.None, c.OnSpaceUp());
        Assert.Equal(RecordingState.Idle, c.State);
    }

    [Fact]
    public void OnEscape_FromRecording_CancelsAndReturnsToIdle()
    {
        var c = new RecordingController();
        c.OnSpaceDown();
        Assert.Equal(RecordingAction.CancelRecording, c.OnEscape());
        Assert.Equal(RecordingState.Idle, c.State);
    }

    [Fact]
    public void OnEscape_FromIdle_NoOp()
    {
        var c = new RecordingController();
        Assert.Equal(RecordingAction.None, c.OnEscape());
        Assert.Equal(RecordingState.Idle, c.State);
    }

    [Fact]
    public void OnCancel_FromIdle_ExitsSession()
    {
        var c = new RecordingController();
        Assert.Equal(RecordingAction.ExitSession, c.OnCancel());
    }

    [Fact]
    public void OnCancel_FromRecording_CancelsRecording()
    {
        var c = new RecordingController();
        c.OnSpaceDown();
        Assert.Equal(RecordingAction.CancelRecording, c.OnCancel());
        Assert.Equal(RecordingState.Idle, c.State);
    }

    [Fact]
    public void OnSlashRecord_FromIdle_Starts()
    {
        var c = new RecordingController();
        Assert.Equal(RecordingAction.StartRecording, c.OnSlashRecord());
        Assert.Equal(RecordingState.Recording, c.State);
    }

    [Fact]
    public void OnSlashRecord_FromRecording_FriendlyMessage()
    {
        var c = new RecordingController();
        c.OnSlashRecord();
        Assert.Equal(RecordingAction.FriendlyMessage, c.OnSlashRecord());
        Assert.Equal(RecordingState.Recording, c.State);
    }

    [Fact]
    public void OnSlashStop_FromRecording_Stops()
    {
        var c = new RecordingController();
        c.OnSlashRecord();
        Assert.Equal(RecordingAction.StopRecording, c.OnSlashStop());
        Assert.Equal(RecordingState.Idle, c.State);
    }

    [Fact]
    public void OnSlashStop_FromIdle_FriendlyMessage()
    {
        var c = new RecordingController();
        Assert.Equal(RecordingAction.FriendlyMessage, c.OnSlashStop());
        Assert.Equal(RecordingState.Idle, c.State);
    }

    [Fact]
    public void ResetToIdle_RestoresFromRecording()
    {
        var c = new RecordingController();
        c.OnSpaceDown();
        c.ResetToIdle();
        Assert.Equal(RecordingState.Idle, c.State);
    }
}
