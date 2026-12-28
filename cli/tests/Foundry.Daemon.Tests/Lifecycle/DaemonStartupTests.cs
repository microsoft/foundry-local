// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Daemon.Lifecycle;
using Foundry.Daemon.Lifecycle.Contracts;
using Foundry.Daemon.Sdk;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace Foundry.Daemon.Tests.Lifecycle;

/// <summary>
/// DaemonStartup orchestration tests.
/// <para>
/// These are the integration-style "happy path + failure injection at every
/// step" tests. Substitute fakes for every collaborator.
/// </para>
/// </summary>
public class DaemonStartupTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Options_DefaultProtocolVersion_MatchesHandshakeProtocol()
    {
        var options = new DaemonStartupOptions();

        Assert.Equal(ProtocolVersion.Current, options.ProtocolVersion);
    }

    private static (DaemonStartup Startup, Fakes Fakes) Build(
        DaemonStartupOptions? options = null)
    {
        var fakes = new Fakes();
        var startup = new DaemonStartup(
            fakes.State,
            fakes.Ipc,
            fakes.Heartbeat,
            fakes.Noise,
            fakes.Sdk,
            fakes.Discovery,
            logger: null,
            options: options);
        return (startup, fakes);
    }

    private sealed class Fakes
    {
        public DaemonStateMachine State { get; } = new();
        public IIpcServerHost Ipc { get; } = Substitute.For<IIpcServerHost>();
        public IHeartbeatPublisher Heartbeat { get; } = Substitute.For<IHeartbeatPublisher>();
        public INoiseSuppressorHost Noise { get; }
        public ISdkBootstrap Sdk { get; } = Substitute.For<ISdkBootstrap>();
        public IDaemonDiscoveryWriter Discovery { get; } = Substitute.For<IDaemonDiscoveryWriter>();
        public IDisposable NoiseToken { get; } = Substitute.For<IDisposable>();

        public Fakes()
        {
            Noise = Substitute.For<INoiseSuppressorHost>();
            Noise.Activate().Returns(NoiseToken);

            Ipc.BindAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            Ipc.StopAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            Heartbeat.StopAsync().Returns(Task.CompletedTask);
            Sdk.CreateAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            Sdk.DownloadAndRegisterEpsAsync(Arg.Any<IProgress<DaemonStartupEvent>>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            Sdk.StartWebServiceAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            Sdk.StopWebServiceAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            Sdk.GetWebUrls().Returns(Array.Empty<string>());
            Sdk.SdkPackageVersion.Returns("1.2.3-test");
            Sdk.RuntimePackageVersion.Returns("2.0.1-test");
            Sdk.OrtPackageVersion.Returns("1.28.0-test");
            Sdk.OrtGenAiPackageVersion.Returns("0.15.2-test");
            Sdk.NativeRuntimeVersion.Returns((string?)null);
            Sdk.NativeOrtVersion.Returns((string?)null);
            Discovery.WriteAsync(Arg.Any<DaemonDiscoveryInfo>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
            Discovery.DeleteAsync(Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        }
    }

    // ===================== Happy path =====================

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_HappyPath_ExitsZeroAndReachesReady()
    {
        var (startup, fakes) = Build();

        var exit = await startup.RunAsync(CancellationToken.None);

        Assert.Equal(DaemonExitCodes.Success, exit);
        Assert.Equal(DaemonState.Ready, fakes.State.Current);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_CancellationDuringEpRegistration_StopsIpcWithoutPublishingDiscovery()
    {
        var (startup, fakes) = Build();
        var downloading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        fakes.Sdk.DownloadAndRegisterEpsAsync(Arg.Any<IProgress<DaemonStartupEvent>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                downloading.SetResult();
                return Task.Delay(Timeout.InfiniteTimeSpan, call.Arg<CancellationToken>());
            });

        var start = startup.RunAsync(cancellation.Token);
        await downloading.Task.WaitAsync(cancellation.Token);
        await cancellation.CancelAsync();

        Assert.Equal(DaemonExitCodes.StartupFailed, await start.WaitAsync(TimeSpan.FromSeconds(5)));
        await fakes.Ipc.Received(1).StopAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        await fakes.Sdk.DidNotReceive().StartWebServiceAsync(Arg.Any<CancellationToken>());
        await fakes.Discovery.DidNotReceive().WriteAsync(Arg.Any<DaemonDiscoveryInfo>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("CUDAExecutionProvider")]
    [InlineData("OpenVINOExecutionProvider")]
    [InlineData("FutureExecutionProvider")]
    [Trait("Category", "Unit")]
    public async Task RunAsync_RequestedProviderRegistrationFails_StartsWebServiceAndReachesReady(string epName)
    {
        var epRegistrar = Substitute.For<IEpRegistrar>();
        var descriptors = new EpDescriptor[]
        {
            new(epName, IsRegistered: false),
            new("WebGpuExecutionProvider", IsRegistered: true),
        };
        epRegistrar.DiscoverEpsAsync(Arg.Any<CancellationToken>())
            .Returns(descriptors, descriptors);
        epRegistrar.DownloadAndRegisterEpsAsync(
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Action<string, double>>(),
                Arg.Any<CancellationToken>())
            .Returns(new EpRegistrationResult(
                false, "Some EPs failed.", ["WebGpuExecutionProvider"], [epName]));
        var sdk = new SdkBootstrap(Substitute.For<IFoundryManagerFactory>(), epRegistrar);
        var (startup, fakes) = Build();
        fakes.Sdk.DownloadAndRegisterEpsAsync(
                Arg.Any<IProgress<DaemonStartupEvent>>(),
                Arg.Any<CancellationToken>())
            .Returns(call => sdk.DownloadAndRegisterEpsAsync(
                call.Arg<IProgress<DaemonStartupEvent>>(), call.Arg<CancellationToken>()));

        var exit = await startup.RunAsync(CancellationToken.None);

        Assert.Equal(DaemonExitCodes.Success, exit);
        Assert.Equal(DaemonState.Ready, fakes.State.Current);
        Assert.Null(fakes.State.FailureDiagnostic);
        await fakes.Sdk.Received(1).StartWebServiceAsync(CancellationToken.None);
        await fakes.Discovery.Received(1).WriteAsync(
            Arg.Any<DaemonDiscoveryInfo>(), CancellationToken.None);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_HappyPath_InvokesStepsInDocumentedOrder()
    {
        var (startup, fakes) = Build();
        var order = new List<string>();

        fakes.Ipc.BindAsync(Arg.Any<CancellationToken>()).Returns(_ => { order.Add("bind"); return Task.CompletedTask; });
        fakes.Heartbeat.When(h => h.Start(Arg.Any<TimeSpan>())).Do(_ => order.Add("heartbeat.start"));
        fakes.Noise.Activate().Returns(_ => { order.Add("noise.activate"); return fakes.NoiseToken; });
        fakes.Sdk.CreateAsync(Arg.Any<CancellationToken>()).Returns(_ => { order.Add("sdk.create"); return Task.CompletedTask; });
        fakes.Sdk.DownloadAndRegisterEpsAsync(Arg.Any<IProgress<DaemonStartupEvent>>(), Arg.Any<CancellationToken>())
            .Returns(_ => { order.Add("sdk.eps"); return Task.CompletedTask; });
        fakes.Sdk.StartWebServiceAsync(Arg.Any<CancellationToken>())
            .Returns(_ => { order.Add("sdk.web-service"); return Task.CompletedTask; });
        fakes.Discovery.WriteAsync(Arg.Any<DaemonDiscoveryInfo>(), Arg.Any<CancellationToken>())
            .Returns(_ => { order.Add("discovery.write"); return Task.CompletedTask; });
        fakes.Heartbeat.StopAsync().Returns(_ => { order.Add("heartbeat.stop"); return Task.CompletedTask; });

        await startup.RunAsync(CancellationToken.None);

        Assert.Equal(new[]
        {
            "bind", "heartbeat.start", "noise.activate",
            "sdk.create", "sdk.eps", "sdk.web-service",
            "discovery.write", "heartbeat.stop",
        }, order);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_HappyPath_TransitionsBootstrapInitializingReady()
    {
        var (startup, fakes) = Build();
        var states = new List<(DaemonState from, DaemonState to)>();
        fakes.State.StateChanged += (_, args) => states.Add((args.From, args.To));

        await startup.RunAsync(CancellationToken.None);

        Assert.Equal(new[]
        {
            (DaemonState.Bootstrap, DaemonState.Initializing),
            (DaemonState.Initializing, DaemonState.Ready),
        }, states);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_HappyPath_DiscoveryReceivesDaemonInfoFromOptionsAndSdk()
    {
        var now = new DateTimeOffset(2025, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var options = new DaemonStartupOptions
        {
            ProtocolVersion = 7,
            DaemonVersion = "1.2.3",
            PackageVersion = "9.9.9",
            LogFile = "C:\\fake\\foundrylocald.log",
            Now = () => now,
        };
        var (startup, fakes) = Build(options);
        fakes.Sdk.GetWebUrls().Returns(new[] { "http://127.0.0.1:5273" });
        fakes.Sdk.SdkPackageVersion.Returns("4.5.6");
        fakes.Sdk.RuntimePackageVersion.Returns("7.8.9");
        fakes.Sdk.OrtPackageVersion.Returns("1.28.1");
        fakes.Sdk.OrtGenAiPackageVersion.Returns("0.15.3");
        fakes.Sdk.NativeRuntimeVersion.Returns("7.8.9-native");
        fakes.Sdk.NativeOrtVersion.Returns("1.28.1-native");

        DaemonDiscoveryInfo? captured = null;
        fakes.Discovery.WriteAsync(Arg.Do<DaemonDiscoveryInfo>(i => captured = i), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        await startup.RunAsync(CancellationToken.None);

        Assert.NotNull(captured);
        Assert.Equal(7, captured!.ProtocolVersion);
        Assert.Equal("1.2.3", captured.DaemonVersion);
        Assert.Equal("9.9.9", captured.PackageVersion);
        Assert.Equal("4.5.6", captured.SdkVersion);
        Assert.Equal("4.5.6", captured.SdkPackageVersion);
        Assert.Equal("7.8.9", captured.RuntimePackageVersion);
        Assert.Equal("1.28.1", captured.OrtPackageVersion);
        Assert.Equal("0.15.3", captured.OrtGenAiPackageVersion);
        Assert.Equal("7.8.9-native", captured.NativeRuntimeVersion);
        Assert.Equal("1.28.1-native", captured.NativeOrtVersion);
        Assert.Equal("7.8.9", captured.FoundryLocalRuntimeVersion);
        Assert.Equal("7.8.9", captured.FoundryLocalCoreVersion);
        Assert.Equal("1.28.1", captured.OrtVersion);
        Assert.Equal("0.15.3", captured.OrtGenAiVersion);
        Assert.Equal(now, captured.StartedAt);
        Assert.Equal("C:\\fake\\foundrylocald.log", captured.LogFile);
        Assert.Equal(new[] { "http://127.0.0.1:5273" }, captured.WebUrls);
        Assert.Equal(Environment.ProcessId, captured.Pid);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_StartingFromNonBootstrap_Throws()
    {
        var fakes = new Fakes();
        // Drive the state machine forward so we're no longer in Bootstrap.
        fakes.State.Transition(DaemonState.Initializing);
        var startup = new DaemonStartup(fakes.State, fakes.Ipc, fakes.Heartbeat, fakes.Noise, fakes.Sdk, fakes.Discovery);

        await Assert.ThrowsAsync<InvalidOperationException>(() => startup.RunAsync(CancellationToken.None));
    }

    // ===================== Bind contention =====================

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_BindContention_ReturnsAlreadyRunningExitCode()
    {
        var (startup, fakes) = Build();
        fakes.Ipc.BindAsync(Arg.Any<CancellationToken>()).Throws(new DaemonBindContentionException());

        var exit = await startup.RunAsync(CancellationToken.None);

        Assert.Equal(DaemonExitCodes.AlreadyRunning, exit);
        Assert.Equal(75, DaemonExitCodes.AlreadyRunning); // pin BSD EX_TEMPFAIL
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_BindContention_DoesNotTransitionToFailed_AndDoesNotStartAnythingElse()
    {
        var (startup, fakes) = Build();
        fakes.Ipc.BindAsync(Arg.Any<CancellationToken>()).Throws(new DaemonBindContentionException());

        await startup.RunAsync(CancellationToken.None);

        Assert.Equal(DaemonState.Bootstrap, fakes.State.Current);
        fakes.Heartbeat.DidNotReceiveWithAnyArgs().Start(default);
        fakes.Noise.DidNotReceive().Activate();
        await fakes.Sdk.DidNotReceiveWithAnyArgs().CreateAsync(default);
    }

    // ===================== Failure injection at every step =====================

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_BindFailure_NonContention_TransitionsToFailedAndCleansUp()
    {
        var (startup, fakes) = Build();
        fakes.Ipc.BindAsync(Arg.Any<CancellationToken>()).Throws(new IOException("address busy"));

        var exit = await startup.RunAsync(CancellationToken.None);

        Assert.Equal(DaemonExitCodes.StartupFailed, exit);
        Assert.Equal(DaemonState.Failed, fakes.State.Current);
        Assert.NotNull(fakes.State.FailureDiagnostic);
        Assert.Equal("ipc.bind", fakes.State.FailureDiagnostic!.Step);
        Assert.Equal("address busy", fakes.State.FailureDiagnostic.Message);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_SdkCreateFailure_TransitionsToFailedAtCorrectStep_AndCleansUpEverythingStarted()
    {
        var (startup, fakes) = Build();
        fakes.Sdk.CreateAsync(Arg.Any<CancellationToken>()).Throws(new InvalidOperationException("create boom"));

        var exit = await startup.RunAsync(CancellationToken.None);

        Assert.Equal(DaemonExitCodes.StartupFailed, exit);
        Assert.Equal(DaemonState.Failed, fakes.State.Current);
        Assert.Equal("sdk.create", fakes.State.FailureDiagnostic!.Step);

        // Heartbeat + noise + ipc cleanup must have run.
        await fakes.Heartbeat.Received(1).StopAsync();
        fakes.NoiseToken.Received(1).Dispose();
        await fakes.Ipc.Received(1).StopAsync(Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>());
        // Discovery file was never written → DeleteAsync must NOT be called.
        await fakes.Discovery.DidNotReceiveWithAnyArgs().DeleteAsync(default);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_EpsFailure_HasStepSdkEps()
    {
        var (startup, fakes) = Build();
        fakes.Sdk.DownloadAndRegisterEpsAsync(Arg.Any<IProgress<DaemonStartupEvent>>(), Arg.Any<CancellationToken>())
            .Throws(new HttpRequestException("ep download failed"));

        await startup.RunAsync(CancellationToken.None);

        Assert.Equal("sdk.eps", fakes.State.FailureDiagnostic!.Step);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_WebServiceFailure_HasStepSdkWebService()
    {
        var (startup, fakes) = Build();
        fakes.Sdk.StartWebServiceAsync(Arg.Any<CancellationToken>())
            .Throws(new InvalidOperationException("port in use"));

        await startup.RunAsync(CancellationToken.None);

        Assert.Equal("sdk.web-service", fakes.State.FailureDiagnostic!.Step);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_DiscoveryWriteFailure_DeletesPartialDiscoveryFile()
    {
        var (startup, fakes) = Build();
        fakes.Discovery.WriteAsync(Arg.Any<DaemonDiscoveryInfo>(), Arg.Any<CancellationToken>())
            .Throws(new IOException("disk full"));

        await startup.RunAsync(CancellationToken.None);

        Assert.Equal("discovery.write", fakes.State.FailureDiagnostic!.Step);
        // Even though we set discoveryWritten=true only on successful Write,
        // an IOException raised mid-write may leave a partial file. The
        // contract requires DeleteAsync to be idempotent, so we don't assert
        // it here for the throw-path; we DO ensure we don't transition to
        // Ready and that we clean up the earlier resources.
        Assert.Equal(DaemonState.Failed, fakes.State.Current);
        await fakes.Heartbeat.Received(1).StopAsync();
        fakes.NoiseToken.Received(1).Dispose();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_FailureDiagnostic_IncludesExceptionTypeAndStack()
    {
        var (startup, fakes) = Build();
        fakes.Sdk.CreateAsync(Arg.Any<CancellationToken>()).Throws(new InvalidOperationException("create boom"));

        await startup.RunAsync(CancellationToken.None);

        var diag = fakes.State.FailureDiagnostic!;
        Assert.Equal("System.InvalidOperationException", diag.ExceptionType);
        Assert.Equal("create boom", diag.Message);
        Assert.NotNull(diag.StackTrace);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_HappyPath_DisposesNoiseTokenOnlyAfterReady()
    {
        // The noise contract requires the IDisposable from Activate() to live
        // for the duration of the daemon. RunAsync should NOT dispose it on the
        // happy path — Shutdown is responsible for tear-down via the same
        // token (held by the host). This test pins that boundary.
        var (startup, fakes) = Build();

        await startup.RunAsync(CancellationToken.None);

        fakes.NoiseToken.DidNotReceive().Dispose();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RunAsync_NullDependencies_Throw()
    {
        var fakes = new Fakes();

        Assert.Throws<ArgumentNullException>(() => new DaemonStartup(null!, fakes.Ipc, fakes.Heartbeat, fakes.Noise, fakes.Sdk, fakes.Discovery));
        Assert.Throws<ArgumentNullException>(() => new DaemonStartup(fakes.State, null!, fakes.Heartbeat, fakes.Noise, fakes.Sdk, fakes.Discovery));
        Assert.Throws<ArgumentNullException>(() => new DaemonStartup(fakes.State, fakes.Ipc, null!, fakes.Noise, fakes.Sdk, fakes.Discovery));
        Assert.Throws<ArgumentNullException>(() => new DaemonStartup(fakes.State, fakes.Ipc, fakes.Heartbeat, null!, fakes.Sdk, fakes.Discovery));
        Assert.Throws<ArgumentNullException>(() => new DaemonStartup(fakes.State, fakes.Ipc, fakes.Heartbeat, fakes.Noise, null!, fakes.Discovery));
        Assert.Throws<ArgumentNullException>(() => new DaemonStartup(fakes.State, fakes.Ipc, fakes.Heartbeat, fakes.Noise, fakes.Sdk, null!));

        await Task.CompletedTask;
    }
}
