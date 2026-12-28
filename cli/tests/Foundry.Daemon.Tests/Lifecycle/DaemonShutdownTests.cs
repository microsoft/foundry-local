// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.Daemon.Lifecycle;
using Foundry.Daemon.Lifecycle.Contracts;
using Foundry.Daemon.Sdk;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using MEL = Microsoft.Extensions.Logging;

namespace Foundry.Daemon.Tests.Lifecycle;

/// <summary>
/// DaemonShutdown orchestration tests, including the
/// "in-flight request gets a graceful cancel" integration-style test.
/// </summary>
public class DaemonShutdownTests
{
    private sealed class Fakes
    {
        public DaemonStateMachine State { get; }
        public IIpcServerHost Ipc { get; } = Substitute.For<IIpcServerHost>();
        public IModelLifecycleHost Models { get; } = Substitute.For<IModelLifecycleHost>();
        public ISdkBootstrap Sdk { get; } = Substitute.For<ISdkBootstrap>();
        public IDaemonDiscoveryWriter Discovery { get; } = Substitute.For<IDaemonDiscoveryWriter>();
        public RecordingLogger<DaemonShutdown> Logger { get; } = new();

        public Fakes(DaemonState initial = DaemonState.Ready)
        {
            // Drive the state machine to the desired starting state via legal
            // transitions; Ready is the typical starting state for shutdown.
            State = new DaemonStateMachine();
            switch (initial)
            {
                case DaemonState.Bootstrap:
                    break;
                case DaemonState.Initializing:
                    State.Transition(DaemonState.Initializing);
                    break;
                case DaemonState.Ready:
                    State.Transition(DaemonState.Initializing);
                    State.Transition(DaemonState.Ready);
                    break;
                case DaemonState.Stopping:
                    State.Transition(DaemonState.Initializing);
                    State.Transition(DaemonState.Ready);
                    State.Transition(DaemonState.Stopping);
                    break;
                case DaemonState.Failed:
                    State.TransitionToFailed(new StartupFailure("x", "y", "z", null));
                    break;
            }

            Ipc.StopAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            Models.DrainSessionsAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            Models.UnloadAllAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            Sdk.StopWebServiceAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
#pragma warning disable CA2012 // Configure the substitute's ValueTask without consuming it.
            Sdk.DisposeAsync().Returns(ValueTask.CompletedTask);
#pragma warning restore CA2012
            Discovery.DeleteAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        }

        public DaemonShutdown Build(DaemonShutdownOptions? options = null) =>
            new(State, Ipc, Models, Sdk, Discovery, Logger, options);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_FromReady_TransitionsToStoppingAndExitsZero()
    {
        var fakes = new Fakes(DaemonState.Ready);
        var shutdown = fakes.Build();

        var exit = await shutdown.RunAsync(CancellationToken.None);

        Assert.Equal(DaemonExitCodes.Success, exit);
        Assert.Equal(DaemonState.Stopping, fakes.State.Current);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_InvokesStepsInDocumentedOrder()
    {
        var fakes = new Fakes();
        var order = new List<string>();
        fakes.Ipc.StopAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ => { order.Add("ipc.stop"); return Task.CompletedTask; });
        fakes.Models.UnloadAllAsync(Arg.Any<CancellationToken>())
            .Returns(_ => { order.Add("models.unload"); return Task.CompletedTask; });
        fakes.Sdk.StopWebServiceAsync(Arg.Any<CancellationToken>())
            .Returns(_ => { order.Add("sdk.stop"); return Task.CompletedTask; });
        fakes.Models.DrainSessionsAsync(Arg.Any<CancellationToken>())
            .Returns(_ => { order.Add("sessions.drain"); return Task.CompletedTask; });
#pragma warning disable CA2012 // Configure the substitute's ValueTask without consuming it.
        fakes.Sdk.DisposeAsync()
            .Returns(_ => { order.Add("sdk.dispose"); return ValueTask.CompletedTask; });
#pragma warning restore CA2012
        fakes.Discovery.DeleteAsync(Arg.Any<CancellationToken>())
            .Returns(_ => { order.Add("discovery.delete"); return Task.CompletedTask; });

        var options = new DaemonShutdownOptions { LogFlush = () => order.Add("logs.flush") };
        await fakes.Build(options).RunAsync(CancellationToken.None);

        Assert.Equal(new[]
        {
            "ipc.stop", "models.unload", "sdk.stop", "sessions.drain", "sdk.dispose", "logs.flush", "discovery.delete",
        }, order);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_PassesGracePeriodToIpcStop()
    {
        var fakes = new Fakes();
        var shutdown = fakes.Build(new DaemonShutdownOptions { GracePeriod = TimeSpan.FromSeconds(7) });

        await shutdown.RunAsync(CancellationToken.None);

        await fakes.Ipc.Received(1).StopAsync(TimeSpan.FromSeconds(7), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_DefaultGracePeriod_IsFiveSeconds()
    {
        var fakes = new Fakes();
        await fakes.Build().RunAsync(CancellationToken.None);

        await fakes.Ipc.Received(1).StopAsync(TimeSpan.FromSeconds(5), Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_AlreadyStopping_IsNoOp()
    {
        var fakes = new Fakes(DaemonState.Stopping);
        var shutdown = fakes.Build();

        var exit = await shutdown.RunAsync(CancellationToken.None);

        Assert.Equal(DaemonExitCodes.Success, exit);
        await fakes.Ipc.DidNotReceiveWithAnyArgs().StopAsync(default, default);
        await fakes.Models.DidNotReceiveWithAnyArgs().UnloadAllAsync(default);
        await fakes.Models.DidNotReceiveWithAnyArgs().DrainSessionsAsync(default);
        await fakes.Sdk.DidNotReceiveWithAnyArgs().StopWebServiceAsync(default);
        await fakes.Sdk.DidNotReceiveWithAnyArgs().DisposeAsync();
        await fakes.Discovery.DidNotReceiveWithAnyArgs().DeleteAsync(default);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_AlreadyFailed_IsNoOp()
    {
        var fakes = new Fakes(DaemonState.Failed);

        var exit = await fakes.Build().RunAsync(CancellationToken.None);

        Assert.Equal(DaemonExitCodes.Success, exit);
        await fakes.Discovery.DidNotReceiveWithAnyArgs().DeleteAsync(default);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_FromBootstrap_AlsoWorks()
    {
        // Shutdown can be invoked even before Initializing (CLI may issue
        // daemon.shutdown during Bootstrap per the allowed-op matrix).
        var fakes = new Fakes(DaemonState.Bootstrap);

        var exit = await fakes.Build().RunAsync(CancellationToken.None);

        Assert.Equal(DaemonExitCodes.Success, exit);
        Assert.Equal(DaemonState.Stopping, fakes.State.Current);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_StepFailure_DoesNotShortCircuitSubsequentSteps()
    {
        var fakes = new Fakes();
        // Models.UnloadAll throws — the chain must still call StopWebServiceAsync,
        // log flush, and delete daemon.json.
        fakes.Models.UnloadAllAsync(Arg.Any<CancellationToken>()).Throws(new InvalidOperationException("boom"));

        var exit = await fakes.Build().RunAsync(CancellationToken.None);

        Assert.Equal(DaemonExitCodes.Success, exit);
        await fakes.Sdk.Received(1).StopWebServiceAsync(Arg.Any<CancellationToken>());
        await fakes.Models.Received(1).DrainSessionsAsync(CancellationToken.None);
        await fakes.Sdk.Received(1).DisposeAsync();
        await fakes.Discovery.Received(1).DeleteAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_SdkDisposeFailure_DoesNotSkipDiscoveryCleanup()
    {
        var fakes = new Fakes();
#pragma warning disable CA2012 // Configure the substitute's ValueTask without consuming it.
        fakes.Sdk.DisposeAsync().Returns(ValueTask.FromException(new InvalidOperationException("boom")));
#pragma warning restore CA2012

        var exit = await fakes.Build().RunAsync(CancellationToken.None);

        Assert.Equal(DaemonExitCodes.Success, exit);
        await fakes.Discovery.Received(1).DeleteAsync(Arg.Any<CancellationToken>());
        Assert.Contains("Shutdown step: sdk.dispose", fakes.Logger.Messages);
        Assert.DoesNotContain("Shutdown step completed: sdk.dispose", fakes.Logger.Messages);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Unit")]
    public async Task RunAsync_CancelledWithActiveAudio_DrainsBeforeSdkDisposal(bool preCancelled)
    {
        var fakes = new Fakes();
        var backend = Substitute.For<IAudioBackend>();
        var transcriptionStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var transcriptionResult = new TaskCompletionSource<TranscriptionResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        backend.TranscribeFileAsync("whisper", "pending.wav", null, Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                transcriptionStarted.TrySetResult();
                return transcriptionResult.Task;
            });
        await using var audio = new AudioService(backend);
        await using var chatSessions = new ChatSessionRegistry(Substitute.For<IChatService>());
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromResult<IReadOnlyList<ModelListItem>>(Array.Empty<ModelListItem>()));
        var models = new SdkModelLifecycleHost(catalog, chatSessions, audio);
        var drainStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var protectedDrainStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        fakes.Models.UnloadAllAsync(Arg.Any<CancellationToken>()).Returns(call =>
        {
            var token = call.Arg<CancellationToken>();
            // Invoke the real host first: with no chat sessions, its first pending
            // await is the real audio registry waiting for our transcription.
            var drain = models.UnloadAllAsync(token);
            drainStarted.TrySetResult();
            return drain;
        });
        fakes.Models.DrainSessionsAsync(CancellationToken.None).Returns(_ =>
        {
            var drain = models.DrainSessionsAsync(CancellationToken.None);
            protectedDrainStarted.TrySetResult();
            return drain;
        });
        var sdkDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
#pragma warning disable CA2012 // Configure the substitute's ValueTask without consuming it.
        fakes.Sdk.DisposeAsync().Returns(_ =>
        {
            sdkDisposed.TrySetResult();
            return ValueTask.CompletedTask;
        });
#pragma warning restore CA2012
        using var cancellation = new CancellationTokenSource();
        var transcription = audio.TranscribeFileAsync("whisper", "pending.wav");
        Task<int>? shutdown = null;
        try
        {
            await transcriptionStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (preCancelled)
            {
                cancellation.Cancel();
            }
            shutdown = fakes.Build().RunAsync(cancellation.Token);
            await drainStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (!preCancelled)
            {
                cancellation.Cancel();
            }

            // No sleeps: either cancellation incorrectly finishes shutdown, or
            // shutdown has entered a cancellation-protected real drain (including
            // a retry). In either case it is now safe to inspect disposal.
            await Task.WhenAny(shutdown, protectedDrainStarted.Task).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(sdkDisposed.Task.IsCompleted,
                "SDK manager was disposed while a real audio transcription was still active.");
            Assert.False(shutdown.IsCompleted,
                "Shutdown must remain incomplete until the active audio operation drains.");
        }
        finally
        {
            transcriptionResult.TrySetResult(new TranscriptionResult { Text = "finished" });
            await transcription.WaitAsync(TimeSpan.FromSeconds(5));
            if (shutdown is not null)
            {
                await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        await fakes.Sdk.Received(1).DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_SessionDrainFails_DoesNotDisposeSdkManager()
    {
        var fakes = new Fakes();
        fakes.Models.DrainSessionsAsync(CancellationToken.None)
            .Throws(new InvalidOperationException("session cleanup failed"));

        var exit = await fakes.Build().RunAsync(CancellationToken.None);

        Assert.Equal(DaemonExitCodes.Success, exit);
        await fakes.Sdk.DidNotReceive().DisposeAsync();
        await fakes.Discovery.Received(1).DeleteAsync(Arg.Any<CancellationToken>());
        Assert.DoesNotContain("Shutdown step completed: sdk.dispose", fakes.Logger.Messages);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_LogsSdkDisposeStartAndCompletion()
    {
        var fakes = new Fakes();

        await fakes.Build().RunAsync(CancellationToken.None);

        var start = fakes.Logger.Messages.IndexOf("Shutdown step: sdk.dispose");
        var completed = fakes.Logger.Messages.IndexOf("Shutdown step completed: sdk.dispose");
        Assert.True(start >= 0);
        Assert.True(completed > start);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_DiscoveryDeleteThrowsButShutdownStillExitsZero()
    {
        var fakes = new Fakes();
        fakes.Discovery.DeleteAsync(Arg.Any<CancellationToken>()).Throws(new IOException("permission denied"));

        var exit = await fakes.Build().RunAsync(CancellationToken.None);

        Assert.Equal(DaemonExitCodes.Success, exit);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_LogFlushNull_IsTreatedAsNoOp()
    {
        var fakes = new Fakes();
        var exit = await fakes.Build(new DaemonShutdownOptions { LogFlush = null }).RunAsync(CancellationToken.None);
        Assert.Equal(DaemonExitCodes.Success, exit);
    }

    /// <summary>
    /// Integration-style: an in-flight request handler is waiting on a token
    /// it received from the IPC server. <see cref="DaemonShutdown"/> calls
    /// <see cref="IIpcServerHost.StopAsync"/> with a grace period, which in
    /// turn cancels handler tokens. We simulate the IPC server propagating
    /// shutdown to a handler via a CancellationTokenSource, and assert the
    /// handler's wait completes within the grace period rather than hanging.
    /// </summary>
    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_InFlightRequest_GetsGracefulCancel()
    {
        var fakes = new Fakes();
        using var handlerCts = new CancellationTokenSource();
        var inflight = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromMinutes(5), handlerCts.Token).ConfigureAwait(false);
                return false;
            }
            catch (OperationCanceledException)
            {
                return true;   // handler observed the cancel — that's the contract
            }
        });

        // Stub the IPC server: when StopAsync is invoked, signal the handler
        // CTS (mimicking what the real IpcServer does to in-flight handlers)
        // and then wait up to grace for the handler to drain.
        fakes.Ipc.StopAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(async ci =>
            {
                handlerCts.Cancel();
                using var graceTimeout = new CancellationTokenSource((TimeSpan)ci[0]);
                try { await inflight.WaitAsync(graceTimeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { /* drain timeout — caller will exit anyway */ }
            });

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await fakes.Build(new DaemonShutdownOptions { GracePeriod = TimeSpan.FromSeconds(5) })
                   .RunAsync(CancellationToken.None);
        sw.Stop();

        Assert.True(inflight.IsCompleted);
        Assert.True(await inflight, "handler should have observed the cancel");
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5),
            $"shutdown should have completed well within the grace period; took {sw.Elapsed}");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_NullDependencies_Throw()
    {
        var fakes = new Fakes();

        Assert.Throws<ArgumentNullException>(() => new DaemonShutdown(null!, fakes.Ipc, fakes.Models, fakes.Sdk, fakes.Discovery));
        Assert.Throws<ArgumentNullException>(() => new DaemonShutdown(fakes.State, null!, fakes.Models, fakes.Sdk, fakes.Discovery));
        Assert.Throws<ArgumentNullException>(() => new DaemonShutdown(fakes.State, fakes.Ipc, null!, fakes.Sdk, fakes.Discovery));
        Assert.Throws<ArgumentNullException>(() => new DaemonShutdown(fakes.State, fakes.Ipc, fakes.Models, null!, fakes.Discovery));
        Assert.Throws<ArgumentNullException>(() => new DaemonShutdown(fakes.State, fakes.Ipc, fakes.Models, fakes.Sdk, null!));

        await Task.CompletedTask;
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(MEL.LogLevel logLevel) => true;

        public void Log<TState>(
            MEL.LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }
}
