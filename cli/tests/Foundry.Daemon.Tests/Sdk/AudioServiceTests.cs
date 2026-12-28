// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.Core.Errors;
using Foundry.Daemon.Sdk;
using NSubstitute;

namespace Foundry.Daemon.Tests.Sdk;

[Trait("Category", "Unit")]
public sealed class AudioServiceTests
{
    [Fact]
    public async Task TranscribeFileAsync_ForwardsToBackend_AndReturnsItsResult()
    {
        var backend = new FakeAudioBackend
        {
            TranscribeFileResult = new TranscriptionResult
            {
                Text = "hello world",
                Language = "en",
                DurationSeconds = 1.5,
            },
        };
        var sut = new AudioService(backend);

        var result = await sut.TranscribeFileAsync("whisper", "/tmp/a.wav", "en");

        Assert.Equal("hello world", result.Text);
        Assert.Equal("en", result.Language);
        Assert.Equal(1.5, result.DurationSeconds);
        Assert.Single(backend.TranscribeFileCalls);
        Assert.Equal(("whisper", "/tmp/a.wav", "en"), backend.TranscribeFileCalls[0]);
    }

    [Fact]
    public async Task StreamFileAsync_YieldsBackendEvents()
    {
        var backend = new FakeAudioBackend();
        backend.StreamFileEvents.Add(new TranscriptionEvent { Text = "hello ", IsFinal = false });
        backend.StreamFileEvents.Add(new TranscriptionEvent { Text = "world", IsFinal = true });
        var sut = new AudioService(backend);

        var events = new List<TranscriptionEvent>();
        await foreach (var evt in sut.StreamFileAsync("whisper", "/tmp/a.wav"))
        {
            events.Add(evt);
        }

        Assert.Equal(2, events.Count);
        Assert.Equal("hello ", events[0].Text);
        Assert.True(events[1].IsFinal);
    }

    [Fact]
    public async Task OpenLiveSessionAsync_ReturnsSession_AndAssignsServerSideId()
    {
        var backend = new FakeAudioBackend();
        var sut = new AudioService(backend);

        await using var session = (AudioService.LiveSession)await sut.OpenLiveSessionAsync("whisper", "en");

        Assert.False(string.IsNullOrWhiteSpace(session.SessionId));
        Assert.Single(sut.ActiveSessionIds);
        Assert.Contains(session.SessionId, sut.ActiveSessionIds);
        Assert.Single(backend.OpenLiveCalls);
        Assert.Equal(("whisper", "en"), backend.OpenLiveCalls[0]);
    }

    [Fact]
    public async Task GetLiveSession_ResolvesById_ReturnsSameInstance()
    {
        var backend = new FakeAudioBackend();
        var sut = new AudioService(backend);

        await using var session = (AudioService.LiveSession)await sut.OpenLiveSessionAsync("whisper");

        Assert.Same(session, sut.GetLiveSession(session.SessionId));
        Assert.Null(sut.GetLiveSession("does-not-exist"));
    }

    [Fact]
    public async Task AppendAsync_ForwardsPcmChunks_ToBackend()
    {
        var backend = new FakeAudioBackend();
        var sut = new AudioService(backend);

        await using var session = await sut.OpenLiveSessionAsync("whisper");
        await session.AppendAsync(new byte[] { 1, 2, 3 });
        await session.AppendAsync(new byte[] { 4, 5 });

        var inner = backend.OpenedSessions[0];
        Assert.Equal(2, inner.AppendedChunks.Count);
        Assert.Equal(new byte[] { 1, 2, 3 }, inner.AppendedChunks[0]);
        Assert.Equal(new byte[] { 4, 5 }, inner.AppendedChunks[1]);
    }

    [Fact]
    public async Task ReadEventsAsync_SurfacesBackendEvents_AsTranscriptionEvents()
    {
        var backend = new FakeAudioBackend();
        var sut = new AudioService(backend);

        await using var session = await sut.OpenLiveSessionAsync("whisper");
        var inner = backend.OpenedSessions[0];

        var consumer = Task.Run(async () =>
        {
            var collected = new List<TranscriptionEvent>();
            await foreach (var e in session.ReadEventsAsync())
            {
                collected.Add(e);
            }
            return collected;
        });

        await inner.PushEventAsync(new TranscriptionEvent { Text = "hi", IsFinal = false });
        await inner.PushEventAsync(new TranscriptionEvent { Text = "hi there", IsFinal = true });
        inner.CompleteEvents();

        var events = await consumer;
        Assert.Equal(2, events.Count);
        Assert.Equal("hi", events[0].Text);
        Assert.True(events[1].IsFinal);
    }

    [Fact]
    public async Task StopAsync_ForwardsToBackend()
    {
        var backend = new FakeAudioBackend();
        var sut = new AudioService(backend);

        await using var session = await sut.OpenLiveSessionAsync("whisper");
        await session.StopAsync();

        Assert.Equal(1, backend.OpenedSessions[0].StopCalls);
    }

    [Fact]
    public async Task StopAsync_RacingCloseAsync_StopsAndDisposesBackendExactlyOnce()
    {
        var backend = new FakeAudioBackend();
        await using var sut = new AudioService(backend);
        var session = (AudioService.LiveSession)await sut.OpenLiveSessionAsync("whisper");
        var inner = backend.OpenedSessions[0];
        var stopRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inner.StopDelay = stopRelease.Task;

        var stop = session.StopAsync();
        await inner.StopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var close = session.CloseAsync(CancellationToken.None);

        stopRelease.TrySetResult();
        await Task.WhenAll(stop, close);

        Assert.Equal(1, inner.StopCalls);
        Assert.Equal(1, inner.DisposeCalls);
    }

    [Fact]
    public async Task CloseAsync_CancellationCancelsBackendStop_WaitsForStopBeforeDispose_AndAllowsUnload()
    {
        var backend = new FakeAudioBackend();
        await using var audio = new AudioService(backend);
        var session = (AudioService.LiveSession)await audio.OpenLiveSessionAsync(
            "whisper",
            "whisper-id",
            language: null,
            CancellationToken.None);
        var inner = backend.OpenedSessions[0];
        var releaseStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inner.StopDelay = releaseStop.Task;
        using var cancellation = new CancellationTokenSource();

        var close = session.CloseAsync(cancellation.Token);
        await inner.StopStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        try
        {
            Assert.True(inner.StopCancellationToken.IsCancellationRequested);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => close.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.True(inner.StopCompleted.Task.IsCompleted);
            Assert.False(inner.DisposedBeforeStopCompleted);

            var unloadCalls = 0;
            await audio.CloseModelAsync(
                "whisper-id",
                _ =>
                {
                    unloadCalls++;
                    return Task.CompletedTask;
                },
                CancellationToken.None);

            Assert.Equal(1, unloadCalls);
        }
        finally
        {
            releaseStop.TrySetResult();
            await Record.ExceptionAsync(() => close.WaitAsync(TimeSpan.FromSeconds(5)));
        }

        Assert.Equal(1, inner.StopCalls);
        Assert.Equal(1, inner.DisposeCalls);
    }

    [Fact]
    public async Task DisposeAsync_DisposesBackendSession_AndRemovesFromRegistry()
    {
        var backend = new FakeAudioBackend();
        var sut = new AudioService(backend);

        var session = (AudioService.LiveSession)await sut.OpenLiveSessionAsync("whisper");
        var sessionId = session.SessionId;

        await session.DisposeAsync();

        Assert.Equal(1, backend.OpenedSessions[0].DisposeCalls);
        Assert.Null(sut.GetLiveSession(sessionId));
        Assert.Empty(sut.ActiveSessionIds);
    }

    [Fact]
    public async Task DisposeAsync_AfterFailedStop_DrainsWithoutRethrowingStopFailure()
    {
        var backend = new FakeAudioBackend();
        await using var audio = new AudioService(backend);
        var session = await audio.OpenLiveSessionAsync("whisper");
        var inner = Assert.Single(backend.OpenedSessions);
        var failure = new IOException("stop failed");
        inner.StopException = failure;

        Assert.Same(failure, await Assert.ThrowsAsync<IOException>(() => session.StopAsync()));
        await session.DisposeAsync();

        Assert.Equal(1, inner.DisposeCalls);
        Assert.Empty(audio.ActiveSessionIds);
    }

    [Fact]
    public async Task DisposeAsync_IsIdempotent()
    {
        var backend = new FakeAudioBackend();
        var sut = new AudioService(backend);

        var session = await sut.OpenLiveSessionAsync("whisper");
        await session.DisposeAsync();
        await session.DisposeAsync();
        await session.DisposeAsync();

        // DisposeAsync forwards exactly once — second/third calls return early.
        Assert.Equal(1, backend.OpenedSessions[0].DisposeCalls);
    }

    [Fact]
    public async Task ModelShutdown_StopsLiveSessionBeforeUnloadingModel()
    {
        var backend = new FakeAudioBackend();
        await using var audio = new AudioService(backend);
        await audio.OpenLiveSessionAsync("whisper");
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>())
            .Returns([new ModelListItem { Id = "whisper-id", Alias = "whisper", DisplayName = "Whisper" }]);
        catalog.UnloadAsync("whisper-id", Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                Assert.Equal(1, backend.OpenedSessions[0].StopCalls);
                Assert.Equal(1, backend.OpenedSessions[0].DisposeCalls);
                return Task.CompletedTask;
            });
        await using var chatSessions = new ChatSessionRegistry(Substitute.For<IChatService>());
        var host = new SdkModelLifecycleHost(catalog, chatSessions, audio);

        await host.UnloadAllAsync(CancellationToken.None);

        await catalog.Received(1).UnloadAsync("whisper-id", Arg.Any<CancellationToken>());
        Assert.Empty(audio.ActiveSessionIds);
    }

    [Fact]
    public async Task CloseModelAsync_ActivelyClosesLiveSessionBeforeUnload()
    {
        var backend = new FakeAudioBackend();
        await using var audio = new AudioService(backend);
        var session = await audio.OpenLiveSessionAsync(
            "whisper",
            "whisper-id",
            language: null,
            CancellationToken.None);
        var unloadCalls = 0;
        var close = audio.CloseModelAsync(
            "whisper-id",
            _ =>
            {
                unloadCalls++;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        try
        {
            await close.WaitAsync(TimeSpan.FromSeconds(1));
        }
        finally
        {
            await session.DisposeAsync();
            await close;
        }

        Assert.Equal(1, backend.OpenedSessions[0].StopCalls);
        Assert.Equal(1, backend.OpenedSessions[0].DisposeCalls);
        Assert.Equal(1, unloadCalls);
    }

    [Fact]
    public async Task CloseModelAsync_WaitsForInFlightAppendBeforeStoppingDisposingAndUnloading()
    {
        var backend = new FakeAudioBackend();
        var audio = new AudioService(backend);
        var session = await audio.OpenLiveSessionAsync(
            "whisper",
            "whisper-id",
            language: null,
            CancellationToken.None);
        var inner = backend.OpenedSessions[0];
        var appendRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inner.AppendDelay = appendRelease.Task;
        var append = session.AppendAsync(new byte[] { 1, 2, 3 }).AsTask();
        await inner.AppendStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var unloadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var close = audio.CloseModelAsync(
            "whisper-id",
            _ =>
            {
                unloadStarted.TrySetResult();
                return Task.CompletedTask;
            },
            CancellationToken.None);

        try
        {
            Assert.False(inner.StopStarted.Task.IsCompleted);
            Assert.False(inner.DisposeStarted.Task.IsCompleted);
            Assert.False(unloadStarted.Task.IsCompleted);
        }
        finally
        {
            appendRelease.TrySetResult();
            await Task.WhenAll(append, close).WaitAsync(TimeSpan.FromSeconds(5));
        }

        Assert.True(inner.AppendCompleted.Task.IsCompleted);
        Assert.True(inner.StopStarted.Task.IsCompleted);
        Assert.True(inner.DisposeStarted.Task.IsCompleted);
        Assert.True(unloadStarted.Task.IsCompleted);
    }

    [Fact]
    public async Task AppendAsync_AfterModelClose_IsRejected()
    {
        var backend = new FakeAudioBackend();
        var audio = new AudioService(backend);
        var session = await audio.OpenLiveSessionAsync(
            "whisper",
            "whisper-id",
            language: null,
            CancellationToken.None);

        await audio.CloseModelAsync(
            "whisper-id",
            _ => Task.CompletedTask,
            CancellationToken.None);

        await Assert.ThrowsAsync<ObjectDisposedException>(
            () => session.AppendAsync(new byte[] { 1, 2, 3 }).AsTask());
        Assert.Empty(backend.OpenedSessions[0].AppendedChunks);
    }

    [Fact]
    public async Task DisposeAsync_ConfirmedNativeCleanupFailure_UnregistersAndAllowsUnload()
    {
        var backend = new FakeAudioBackend();
        await using var audio = new AudioService(backend);
        var session = await audio.OpenLiveSessionAsync("whisper", "whisper-id", null, CancellationToken.None);
        var inner = Assert.Single(backend.OpenedSessions);
        inner.DisposeException = new IOException("managed cleanup failed");
        inner.ReleaseNativeResourcesOnDisposeFailure = true;

        await Assert.ThrowsAsync<IOException>(() => session.DisposeAsync().AsTask());
        Assert.Empty(audio.ActiveSessionIds);
        var unloaded = false;
        await audio.CloseModelAsync("whisper-id", _ =>
        {
            unloaded = true;
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.True(unloaded);
    }

    [Fact]
    public async Task CloseModelAsync_WhenLiveCleanupFails_SubsequentUnloadRemainsRejected()
    {
        var backend = new FakeAudioBackend();
        var audio = new AudioService(backend);
        await audio.OpenLiveSessionAsync(
            "whisper",
            "whisper-id",
            language: null,
            CancellationToken.None);
        var cleanupFailure = new InvalidOperationException("native session cleanup failed");
        backend.OpenedSessions[0].DisposeException = cleanupFailure;
        var unloadCalls = 0;

        var firstFailure = await Record.ExceptionAsync(
            () => audio.CloseModelAsync(
                "whisper-id",
                _ =>
                {
                    unloadCalls++;
                    return Task.CompletedTask;
                },
                CancellationToken.None));
        var secondFailure = await Record.ExceptionAsync(
            () => audio.CloseModelAsync(
                "whisper-id",
                _ =>
                {
                    unloadCalls++;
                    return Task.CompletedTask;
                },
                CancellationToken.None));

        Assert.Same(cleanupFailure, firstFailure);
        var guarded = Assert.IsType<ServerException>(secondFailure);
        Assert.Same(cleanupFailure, guarded.InnerException);
        Assert.Contains("could not be confirmed", guarded.Message, StringComparison.Ordinal);
        Assert.Empty(audio.ActiveSessionIds);
        Assert.Equal(0, unloadCalls);

        var openFailure = await Assert.ThrowsAsync<ServerException>(
            () => audio.OpenLiveSessionAsync("whisper", "whisper-id", null, CancellationToken.None));
        Assert.Same(guarded, openFailure);
        var shutdownFailure = await Assert.ThrowsAsync<ServerException>(() => audio.DisposeAsync().AsTask());
        Assert.Same(guarded, shutdownFailure);
        Assert.Equal(1, backend.OpenedSessions[0].DisposeCalls);
    }

    [Fact]
    public async Task CloseAllAsync_OpenLiveSessionAlreadyInFlight_ClosesOpenedSession()
    {
        var backend = new FakeAudioBackend();
        var openRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        backend.OpenLiveDelay = openRelease.Task;
        var audio = new AudioService(backend);
        var open = audio.OpenLiveSessionAsync(
            "whisper",
            "whisper-id",
            language: null,
            CancellationToken.None);
        await backend.OpenLiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var closeAll = audio.CloseAllAsync(CancellationToken.None);
        Assert.False(closeAll.IsCompleted);

        openRelease.TrySetResult();
        var session = await open.WaitAsync(TimeSpan.FromSeconds(5));
        await closeAll.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(1, backend.OpenedSessions[0].StopCalls);
        Assert.Equal(1, backend.OpenedSessions[0].DisposeCalls);
        Assert.Empty(audio.ActiveSessionIds);
        await session.DisposeAsync();
    }

    [Fact]
    public void Constructor_RejectsNullBackend()
    {
        Assert.Throws<ArgumentNullException>(() => new AudioService((IAudioBackend)null!));
    }

    [Fact]
    public async Task IsLiveSupportedAsync_TrueWhenBackendOpensSession()
    {
        var backend = new FakeAudioBackend();
        var sut = new AudioService(backend);
        Assert.True(await sut.IsLiveSupportedAsync("nemotron"));
        Assert.Equal(new[] { "nemotron" }, backend.IsLiveSupportedCalls);
    }

    [Fact]
    public async Task IsLiveSupportedAsync_FalseWhenBackendReportsUnsupported()
    {
        var backend = new FakeAudioBackend { IsLiveSupportedResult = false };
        var sut = new AudioService(backend);
        Assert.False(await sut.IsLiveSupportedAsync("whisper"));
    }

    [Fact]
    public async Task IsLiveSupportedAsync_CachesPerId_BackendProbedAtMostOnce()
    {
        var backend = new FakeAudioBackend { IsLiveSupportedResult = true };
        var sut = new AudioService(backend);
        for (var i = 0; i < 5; i++)
        {
            Assert.True(await sut.IsLiveSupportedAsync("nemotron"));
        }
        Assert.True(await sut.IsLiveSupportedAsync("whisper"));
        // Second-and-later calls for the same id hit the cache; "whisper"
        // is a distinct id and therefore probes the backend exactly once.
        Assert.Equal(2, backend.IsLiveSupportedCalls.Count);
        Assert.Equal("nemotron", backend.IsLiveSupportedCalls[0]);
        Assert.Equal("whisper", backend.IsLiveSupportedCalls[1]);
    }
}
