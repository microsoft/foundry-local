// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Tests.Sdk.Dtos;

[Trait("Category", "Unit")]
public sealed class TranscriptionDtoSourceGenTests
{
    [Fact]
    public void TranscriptionEvent_RoundtripsThroughSdkJsonContext()
    {
        var original = new TranscriptionEvent
        {
            Text = "hello",
            IsFinal = true,
            Language = "en",
            OffsetSeconds = 0.25,
            DurationSeconds = 1.5,
        };

        var json = JsonSerializer.Serialize(original, SdkJsonContext.Default.TranscriptionEvent);
        var roundTripped = JsonSerializer.Deserialize(json, SdkJsonContext.Default.TranscriptionEvent)!;

        Assert.Equal(original.Text, roundTripped.Text);
        Assert.Equal(original.IsFinal, roundTripped.IsFinal);
        Assert.Equal(original.Language, roundTripped.Language);
        Assert.Equal(original.OffsetSeconds, roundTripped.OffsetSeconds);
        Assert.Equal(original.DurationSeconds, roundTripped.DurationSeconds);
    }

    [Fact]
    public void TranscriptionResult_RoundtripsThroughSdkJsonContext()
    {
        var original = new TranscriptionResult
        {
            Text = "good morning",
            Language = "en",
            DurationSeconds = 3.4,
        };

        var json = JsonSerializer.Serialize(original, SdkJsonContext.Default.TranscriptionResult);
        var roundTripped = JsonSerializer.Deserialize(json, SdkJsonContext.Default.TranscriptionResult)!;

        Assert.Equal(original.Text, roundTripped.Text);
        Assert.Equal(original.Language, roundTripped.Language);
        Assert.Equal(original.DurationSeconds, roundTripped.DurationSeconds);
    }

    [Fact]
    public void AudioContracts_RoundtripThroughTestContext()
    {
        var open = new AudioLiveOpenArgs("whisper", "en");
        var openJson = JsonSerializer.Serialize(open, AudioContractsTestJsonContext.Default.AudioLiveOpenArgs);
        Assert.Contains("\"alias_or_id\":\"whisper\"", openJson);

        var openResp = new AudioLiveOpenResponse("abc123");
        var openRespRoundTripped = JsonSerializer.Deserialize(
            JsonSerializer.Serialize(openResp, AudioContractsTestJsonContext.Default.AudioLiveOpenResponse),
            AudioContractsTestJsonContext.Default.AudioLiveOpenResponse)!;
        Assert.Equal("abc123", openRespRoundTripped.SessionId);

        var append = new AudioLiveAppendArgs("abc123", new byte[] { 1, 2, 3, 4 });
        var appendJson = JsonSerializer.Serialize(append, AudioContractsTestJsonContext.Default.AudioLiveAppendArgs);
        var appendRoundTripped = JsonSerializer.Deserialize(appendJson, AudioContractsTestJsonContext.Default.AudioLiveAppendArgs)!;
        Assert.Equal("abc123", appendRoundTripped.SessionId);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, appendRoundTripped.Pcm);
        // byte[] is wire-encoded as base64 by System.Text.Json defaults.
        Assert.Contains("\"pcm\":\"AQIDBA==\"", appendJson);

        var stop = new AudioLiveStopArgs("abc123");
        var stopJson = JsonSerializer.Serialize(stop, AudioContractsTestJsonContext.Default.AudioLiveStopArgs);
        Assert.Contains("\"session_id\":\"abc123\"", stopJson);

        var events = new AudioLiveEventsArgs("abc123");
        var eventsJson = JsonSerializer.Serialize(events, AudioContractsTestJsonContext.Default.AudioLiveEventsArgs);
        Assert.Contains("\"session_id\":\"abc123\"", eventsJson);

        var transcribe = new AudioTranscribeFileArgs("whisper", "/tmp/a.wav", "en");
        var transcribeJson = JsonSerializer.Serialize(transcribe, AudioContractsTestJsonContext.Default.AudioTranscribeFileArgs);
        Assert.Contains("\"file_path\":\"/tmp/a.wav\"", transcribeJson);
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(AudioTranscribeFileArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(AudioLiveOpenArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(AudioLiveOpenResponse))]
[System.Text.Json.Serialization.JsonSerializable(typeof(AudioLiveAppendArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(AudioLiveStopArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(AudioLiveEventsArgs))]
internal sealed partial class AudioContractsTestJsonContext : System.Text.Json.Serialization.JsonSerializerContext { }
