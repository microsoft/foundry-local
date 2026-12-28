// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Ipc;
using Foundry.Daemon.Sdk;

namespace Foundry.Daemon.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class AudioHandlerRegistrationTests
{
    [Fact]
    public void RegisterAll_BindsAllAudioOpIds()
    {
        var dispatcher = ReadyDispatcher();
        SdkHandlerRegistration.RegisterAll(dispatcher, new NoopCatalog(), new NoopChat(), NewAudio());

        Assert.Contains(IpcOps.AudioTranscribeFile, dispatcher.RegisteredOps);
        Assert.Contains(IpcOps.AudioLiveOpen, dispatcher.RegisteredOps);
        Assert.Contains(IpcOps.AudioLiveAppend, dispatcher.RegisteredOps);
        Assert.Contains(IpcOps.AudioLiveStop, dispatcher.RegisteredOps);
        Assert.Contains(IpcOps.AudioLiveEvents, dispatcher.RegisteredOps);
        Assert.Contains(IpcOps.AudioLiveSupported, dispatcher.RegisteredOps);
    }

    [Fact]
    public async Task TranscribeFile_StreamsTranscriptEvents_ThenEmptyResponse()
    {
        var backend = new FakeAudioBackend();
        backend.StreamFileEvents.Add(new TranscriptionEvent { Text = "hello ", IsFinal = false });
        backend.StreamFileEvents.Add(new TranscriptionEvent { Text = "world", IsFinal = true, Language = "en" });
        var audio = new AudioService(backend);
        var dispatcher = ReadyDispatcher();
        SdkHandlerRegistration.RegisterAll(dispatcher, new NoopCatalog(), new NoopChat(), audio);
        var channel = new CapturingChannel();

        var args = new AudioTranscribeFileArgs("whisper", "/tmp/a.wav", "en");
        await dispatcher.DispatchAsync(Request(IpcOps.AudioTranscribeFile, args, AudioTestJsonContext.Default.AudioTranscribeFileArgs), channel, CancellationToken.None);

        Assert.Equal(2, channel.StreamEvents.Count);
        Assert.All(channel.StreamEvents, e => Assert.Equal("transcript", e.eventType));
        var first = JsonSerializer.Deserialize(channel.StreamEvents[0].payload, AudioTestJsonContext.Default.TranscriptionEvent)!;
        Assert.Equal("hello ", first.Text);
        Assert.False(first.IsFinal);
        Assert.Single(channel.Responses);
    }

    [Fact]
    public async Task LiveOpen_ReturnsServerAssignedSessionId_AndRegistersInService()
    {
        var backend = new FakeAudioBackend();
        var audio = new AudioService(backend);
        var dispatcher = ReadyDispatcher();
        SdkHandlerRegistration.RegisterAll(dispatcher, new NoopCatalog(), new NoopChat(), audio);
        var channel = new CapturingChannel();

        await dispatcher.DispatchAsync(
            Request(IpcOps.AudioLiveOpen, new AudioLiveOpenArgs("whisper", "en"), AudioTestJsonContext.Default.AudioLiveOpenArgs),
            channel,
            CancellationToken.None);

        var resp = Assert.Single(channel.Responses);
        var openResp = JsonSerializer.Deserialize(resp, AudioTestJsonContext.Default.AudioLiveOpenResponse)!;
        Assert.False(string.IsNullOrWhiteSpace(openResp.SessionId));
        Assert.NotNull(audio.GetLiveSession(openResp.SessionId));
    }

    [Fact]
    public async Task LiveAppend_ForwardsPcm_ToOpenSession()
    {
        var backend = new FakeAudioBackend();
        var audio = new AudioService(backend);
        var dispatcher = ReadyDispatcher();
        SdkHandlerRegistration.RegisterAll(dispatcher, new NoopCatalog(), new NoopChat(), audio);
        var channel = new CapturingChannel();

        var session = (AudioService.LiveSession)await audio.OpenLiveSessionAsync("whisper");
        await dispatcher.DispatchAsync(
            Request(IpcOps.AudioLiveAppend, new AudioLiveAppendArgs(session.SessionId, new byte[] { 1, 2, 3 }), AudioTestJsonContext.Default.AudioLiveAppendArgs),
            channel,
            CancellationToken.None);

        var inner = backend.OpenedSessions[0];
        Assert.Single(inner.AppendedChunks);
        Assert.Equal(new byte[] { 1, 2, 3 }, inner.AppendedChunks[0]);
        Assert.Single(channel.Responses);
    }

    [Theory]
    [InlineData("", new byte[] { 1 })]
    [InlineData("session-404", new byte[] { 1 })]
    [InlineData("session-404", new byte[0])]
    public async Task LiveAppend_InvalidArgs_ReturnsInvalidArgs(string sessionId, byte[] pcm)
    {
        var backend = new FakeAudioBackend();
        var audio = new AudioService(backend);
        var dispatcher = ReadyDispatcher();
        SdkHandlerRegistration.RegisterAll(dispatcher, new NoopCatalog(), new NoopChat(), audio);
        var channel = new CapturingChannel();

        await dispatcher.DispatchAsync(
            Request(IpcOps.AudioLiveAppend, new AudioLiveAppendArgs(sessionId, pcm), AudioTestJsonContext.Default.AudioLiveAppendArgs),
            channel,
            CancellationToken.None);

        var error = Assert.Single(channel.Errors);
        Assert.Equal(IpcErrorKinds.InvalidArgs, error.errorKind);
        Assert.Empty(channel.Responses);
    }

    [Fact]
    public async Task LiveAppend_NullPcm_ReturnsInvalidArgs()
    {
        var audio = new AudioService(new FakeAudioBackend());
        var dispatcher = ReadyDispatcher();
        SdkHandlerRegistration.RegisterAll(dispatcher, new NoopCatalog(), new NoopChat(), audio);
        var channel = new CapturingChannel();

        await dispatcher.DispatchAsync(
            Request(IpcOps.AudioLiveAppend, new AudioLiveAppendArgs("session-404", null!), AudioTestJsonContext.Default.AudioLiveAppendArgs),
            channel,
            CancellationToken.None);

        var error = Assert.Single(channel.Errors);
        Assert.Equal(IpcErrorKinds.InvalidArgs, error.errorKind);
        Assert.Contains("pcm", error.message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task LiveStop_DisposesAndRemovesSession()
    {
        var backend = new FakeAudioBackend();
        var audio = new AudioService(backend);
        var dispatcher = ReadyDispatcher();
        SdkHandlerRegistration.RegisterAll(dispatcher, new NoopCatalog(), new NoopChat(), audio);
        var channel = new CapturingChannel();

        var session = (AudioService.LiveSession)await audio.OpenLiveSessionAsync("whisper");
        var sessionId = session.SessionId;
        await dispatcher.DispatchAsync(
            Request(IpcOps.AudioLiveStop, new AudioLiveStopArgs(sessionId), AudioTestJsonContext.Default.AudioLiveStopArgs),
            channel,
            CancellationToken.None);

        Assert.Equal(1, backend.OpenedSessions[0].StopCalls);
        Assert.Equal(1, backend.OpenedSessions[0].DisposeCalls);
        Assert.Null(audio.GetLiveSession(sessionId));
        Assert.Single(channel.Responses);
    }

    [Fact]
    public async Task LiveEvents_StreamsBackendEvents_AsTranscriptStreamEvents()
    {
        var backend = new FakeAudioBackend();
        var audio = new AudioService(backend);
        var dispatcher = ReadyDispatcher();
        SdkHandlerRegistration.RegisterAll(dispatcher, new NoopCatalog(), new NoopChat(), audio);
        var channel = new CapturingChannel();

        var session = (AudioService.LiveSession)await audio.OpenLiveSessionAsync("whisper");
        var inner = backend.OpenedSessions[0];

        var dispatchTask = Task.Run(() => dispatcher.DispatchAsync(
            Request(IpcOps.AudioLiveEvents, new AudioLiveEventsArgs(session.SessionId), AudioTestJsonContext.Default.AudioLiveEventsArgs),
            channel,
            CancellationToken.None));

        await inner.PushEventAsync(new TranscriptionEvent { Text = "hi", IsFinal = false });
        await inner.PushEventAsync(new TranscriptionEvent { Text = "hello world", IsFinal = true });
        inner.CompleteEvents();

        await dispatchTask;

        Assert.Equal(2, channel.StreamEvents.Count);
        Assert.All(channel.StreamEvents, e => Assert.Equal("transcript", e.eventType));
        Assert.Single(channel.Responses);
    }

    [Theory]
    [InlineData("")]
    [InlineData("session-404")]
    public async Task LiveEvents_InvalidSession_ReturnsInvalidArgs(string sessionId)
    {
        var audio = new AudioService(new FakeAudioBackend());
        var dispatcher = ReadyDispatcher();
        SdkHandlerRegistration.RegisterAll(dispatcher, new NoopCatalog(), new NoopChat(), audio);
        var channel = new CapturingChannel();

        await dispatcher.DispatchAsync(
            Request(IpcOps.AudioLiveEvents, new AudioLiveEventsArgs(sessionId), AudioTestJsonContext.Default.AudioLiveEventsArgs),
            channel,
            CancellationToken.None);

        var error = Assert.Single(channel.Errors);
        Assert.Equal(IpcErrorKinds.InvalidArgs, error.errorKind);
        Assert.Empty(channel.Responses);
    }

    [Fact]
    public async Task LiveSupported_ReturnsBackendVerdict()
    {
        var backend = new FakeAudioBackend { IsLiveSupportedResult = false };
        var audio = new AudioService(backend);
        var dispatcher = ReadyDispatcher();
        SdkHandlerRegistration.RegisterAll(dispatcher, new NoopCatalog(), new NoopChat(), audio);
        var channel = new CapturingChannel();

        await dispatcher.DispatchAsync(
            Request(IpcOps.AudioLiveSupported, new AudioLiveSupportedArgs("whisper"), AudioTestJsonContext.Default.AudioLiveSupportedArgs),
            channel,
            CancellationToken.None);

        var resp = Assert.Single(channel.Responses);
        var parsed = JsonSerializer.Deserialize(resp, AudioTestJsonContext.Default.AudioLiveSupportedResponse)!;
        Assert.False(parsed.IsSupported);
    }

    private static IpcDispatcher ReadyDispatcher() => new(new ReadyState());

    private static AudioService NewAudio() => new(new FakeAudioBackend());

    private static IpcRequest Request<T>(string opId, T args, System.Text.Json.Serialization.Metadata.JsonTypeInfo<T> typeInfo)
        => new(opId, JsonSerializer.SerializeToElement(args, typeInfo))
        {
            CorrelationId = "cid",
        };

    private sealed class ReadyState : IDaemonStateProvider
    {
        public Foundry.Core.Errors.DaemonState CurrentState => Foundry.Core.Errors.DaemonState.Ready;
        public string? StartupFailureDiagnostic => null;
    }

    private sealed class CapturingChannel : IIpcResponseChannel
    {
        public List<JsonElement> Responses { get; } = new();
        public List<(string eventType, JsonElement payload)> StreamEvents { get; } = new();
        public List<(string errorKind, string message, JsonElement payload)> Errors { get; } = new();
        public Task SendErrorAsync(string c, string o, string k, string m, JsonElement p, CancellationToken ct)
        { Errors.Add((k, m, p.Clone())); return Task.CompletedTask; }
        public Task SendResponseAsync(string c, string o, JsonElement r, CancellationToken ct)
        { Responses.Add(r.Clone()); return Task.CompletedTask; }
        public Task SendProgressAsync(string c, string o, string s, double? p, string? m, JsonElement payload, CancellationToken ct)
            => Task.CompletedTask;
        public Task SendStreamEventAsync(string c, string o, string evt, JsonElement p, CancellationToken ct)
        { StreamEvents.Add((evt, p.Clone())); return Task.CompletedTask; }
    }

    private sealed class NoopCatalog : Foundry.Core.Sdk.IModelCatalogService
    {
        public Task<IReadOnlyList<ModelListItem>> ListAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ModelListItem>>(Array.Empty<ModelListItem>());
        public Task<IReadOnlyList<ModelVariantRow>> ListVariantsAsync(
            bool includeCachePath = false,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ModelVariantRow>>(Array.Empty<ModelVariantRow>());
        public Task<IReadOnlyList<ModelListItem>> ListCachedAsync(
            bool includeCachePath = false,
            CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ModelListItem>>(Array.Empty<ModelListItem>());
        public Task<IReadOnlyList<ModelListItem>> ListLoadedAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<ModelListItem>>(Array.Empty<ModelListItem>());
        public Task<ModelDetail?> GetAsync(string aliasOrId, CancellationToken cancellationToken = default)
            => Task.FromResult<ModelDetail?>(new ModelDetail
            {
                Alias = aliasOrId,
                Id = $"{aliasOrId}-id",
                DisplayName = aliasOrId,
            });
        public Task DownloadAsync(string aliasOrId, IProgress<double>? progress = null, bool force = false, CancellationToken cancellationToken = default)
            => Task.CompletedTask;
        public Task LoadAsync(string aliasOrId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UnloadAsync(string aliasOrId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveFromCacheAsync(string aliasOrId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class NoopChat : Foundry.Core.Sdk.IChatService
    {
        public Task<Foundry.Core.Sdk.IChatSession> CreateSessionAsync(string aliasOrId, CancellationToken cancellationToken = default)
            => throw new NotImplementedException();
    }
}

[System.Text.Json.Serialization.JsonSerializable(typeof(AudioTranscribeFileArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(AudioLiveOpenArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(AudioLiveOpenResponse))]
[System.Text.Json.Serialization.JsonSerializable(typeof(AudioLiveAppendArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(AudioLiveStopArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(AudioLiveEventsArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(AudioLiveSupportedArgs))]
[System.Text.Json.Serialization.JsonSerializable(typeof(AudioLiveSupportedResponse))]
[System.Text.Json.Serialization.JsonSerializable(typeof(TranscriptionEvent))]
internal sealed partial class AudioTestJsonContext : System.Text.Json.Serialization.JsonSerializerContext { }
