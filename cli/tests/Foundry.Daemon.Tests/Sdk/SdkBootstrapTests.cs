// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Versioning;
using Foundry.Daemon.Sdk;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Foundry.Daemon.Tests.Sdk;

/// <summary>
/// Track 1 — Daemon owns EP lifecycle. These tests pin the contract that the
/// daemon no longer makes a platform decision before calling the SDK: the
/// SDK's <c>DiscoverEps()</c> / <c>DownloadAndRegisterEpsAsync</c> are invoked
/// on every host. Platforms with nothing installable surface as an empty
/// pending list from the SDK itself.
/// </summary>
public sealed class SdkBootstrapTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void VersionProperties_ReportEmbeddedPackageMetadata()
    {
        var sdk = new SdkBootstrap(
            Substitute.For<IFoundryManagerFactory>(),
            Substitute.For<IEpRegistrar>());

        Assert.Equal(ComponentVersionManifest.SdkPackageVersion, sdk.SdkPackageVersion);
        Assert.Equal(ComponentVersionManifest.RuntimePackageVersion, sdk.RuntimePackageVersion);
        Assert.Equal(ComponentVersionManifest.OrtPackageVersion, sdk.OrtPackageVersion);
        Assert.Equal(ComponentVersionManifest.OrtGenAiPackageVersion, sdk.OrtGenAiPackageVersion);
        Assert.Null(sdk.NativeRuntimeVersion);
        Assert.Null(sdk.NativeOrtVersion);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DownloadAndRegisterEps_With_Empty_Discover_Invokes_Parameterless_Sdk_Overload()
    {
        var managerFactory = Substitute.For<IFoundryManagerFactory>();
        var epRegistrar = Substitute.For<IEpRegistrar>();
        epRegistrar.DiscoverEpsAsync(Arg.Any<CancellationToken>())
            .Returns(Array.Empty<EpDescriptor>(), Array.Empty<EpDescriptor>());
        epRegistrar.DownloadAndRegisterEpsAsync(Arg.Any<CancellationToken>())
            .Returns(new EpRegistrationResult(true, "No execution providers required.", [], []));

        var sdk = new SdkBootstrap(managerFactory, epRegistrar);
        var progress = new CapturingProgress();

        await sdk.DownloadAndRegisterEpsAsync(progress, CancellationToken.None);

        await epRegistrar.Received(2).DiscoverEpsAsync(Arg.Any<CancellationToken>());
        await epRegistrar.Received(1).DownloadAndRegisterEpsAsync(Arg.Any<CancellationToken>());
        await epRegistrar.DidNotReceive().DownloadAndRegisterEpsAsync(
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<Action<string, double>>(),
            Arg.Any<CancellationToken>());

        // ep-list is emitted (even when empty) so subscribers can advance
        // past the "still waiting for the list" state. No synthetic
        // ep-progress 100% event — daemon Ready transition is independent.
        Assert.Contains(progress.Events, e => e.Kind == "ep-list" && (e.EpNames?.Length ?? -1) == 0);
        Assert.DoesNotContain(progress.Events, e => e.Kind == "ep-progress");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DownloadAndRegisterEps_With_AllRegistered_Eps_Invokes_Parameterless_Sdk_Overload()
    {
        var managerFactory = Substitute.For<IFoundryManagerFactory>();
        var epRegistrar = Substitute.For<IEpRegistrar>();
        var registered = new EpDescriptor[]
        {
            new("CUDA", IsRegistered: true),
            new("DML", IsRegistered: true),
        };
        epRegistrar.DiscoverEpsAsync(Arg.Any<CancellationToken>())
            .Returns(registered, registered);
        epRegistrar.DownloadAndRegisterEpsAsync(Arg.Any<CancellationToken>())
            .Returns(new EpRegistrationResult(true, "Already registered.", ["CUDA", "DML"], []));

        var sdk = new SdkBootstrap(managerFactory, epRegistrar);
        var progress = new CapturingProgress();

        await sdk.DownloadAndRegisterEpsAsync(progress, CancellationToken.None);

        await epRegistrar.Received(1).DownloadAndRegisterEpsAsync(Arg.Any<CancellationToken>());
        await epRegistrar.DidNotReceive().DownloadAndRegisterEpsAsync(
            Arg.Any<IReadOnlyList<string>>(),
            Arg.Any<Action<string, double>>(),
            Arg.Any<CancellationToken>());
        Assert.DoesNotContain(progress.Events, e => e.Kind == "ep-progress");
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DownloadAndRegisterEps_With_Pending_Eps_Invokes_Targeted_Sdk_Overload_With_Progress()
    {
        var managerFactory = Substitute.For<IFoundryManagerFactory>();
        var epRegistrar = Substitute.For<IEpRegistrar>();
        epRegistrar.DiscoverEpsAsync(Arg.Any<CancellationToken>()).Returns(
            new EpDescriptor[]
            {
                new("CUDA", IsRegistered: false),
                new("DML", IsRegistered: true),
            },
            new EpDescriptor[]
            {
                new("CUDA", IsRegistered: true),
                new("DML", IsRegistered: true),
            });

        // Drive the SDK's progress callback so we can assert the daemon
        // marshals it through to the IProgress<DaemonStartupEvent> sink.
        epRegistrar
            .DownloadAndRegisterEpsAsync(
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Action<string, double>>(),
                Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var cb = call.Arg<Action<string, double>>();
                cb("CUDA", 42.0);
                cb("CUDA", 100.0);
                return new EpRegistrationResult(true, "Registered CUDA.", ["CUDA"], []);
            });

        var sdk = new SdkBootstrap(managerFactory, epRegistrar);
        var progress = new CapturingProgress();

        await sdk.DownloadAndRegisterEpsAsync(progress, CancellationToken.None);

        await epRegistrar.Received(1).DownloadAndRegisterEpsAsync(
            Arg.Is<IReadOnlyList<string>>(names => names.Count == 1 && names[0] == "CUDA"),
            Arg.Any<Action<string, double>>(),
            Arg.Any<CancellationToken>());
        await epRegistrar.DidNotReceive().DownloadAndRegisterEpsAsync(Arg.Any<CancellationToken>());

        Assert.Contains(progress.Events, e =>
            e.Kind == "ep-list" && e.EpNames is { Length: 1 } && e.EpNames[0] == "CUDA");
        Assert.Contains(progress.Events, e => e.Kind == "ep-progress" && e.EpName == "CUDA" && e.Percent == 42.0);
        Assert.Contains(progress.Events, e => e.Kind == "ep-progress" && e.EpName == "CUDA" && e.Percent == 100.0);
    }

    [Theory]
    [InlineData("CUDAExecutionProvider")]
    [InlineData("OpenVINOExecutionProvider")]
    [Trait("Category", "Unit")]
    public async Task DownloadAndRegisterEps_Targeted_ResultSuccessButStillUnregistered_Throws(string epName)
    {
        var epRegistrar = Substitute.For<IEpRegistrar>();
        epRegistrar.DiscoverEpsAsync(Arg.Any<CancellationToken>()).Returns(
            new EpDescriptor[] { new(epName, IsRegistered: false) },
            new EpDescriptor[] { new(epName, IsRegistered: false) });
        epRegistrar.DownloadAndRegisterEpsAsync(
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Action<string, double>>(),
                Arg.Any<CancellationToken>())
            .Returns(new EpRegistrationResult(true, "Registration completed.", [], []));
        var sdk = new SdkBootstrap(Substitute.For<IFoundryManagerFactory>(), epRegistrar);

        var exception = await Assert.ThrowsAsync<Foundry.Core.Errors.FoundryException>(
            () => sdk.DownloadAndRegisterEpsAsync(new CapturingProgress(), CancellationToken.None));

        Assert.Equal(Foundry.Core.Errors.ErrorCode.InternalError, exception.ErrorCode);
        Assert.Contains("Registration completed.", exception.Message, StringComparison.Ordinal);
        Assert.Contains($"Still unregistered: {epName}", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DownloadAndRegisterEps_Targeted_ResultFailure_ThrowsWithFailedAndMissingNames()
    {
        var epRegistrar = Substitute.For<IEpRegistrar>();
        epRegistrar.DiscoverEpsAsync(Arg.Any<CancellationToken>()).Returns(
            new EpDescriptor[] { new("CUDA", IsRegistered: false), new("QNN", IsRegistered: false) },
            new EpDescriptor[] { new("CUDA", IsRegistered: true), new("QNN", IsRegistered: false) });
        epRegistrar.DownloadAndRegisterEpsAsync(
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Action<string, double>>(),
                Arg.Any<CancellationToken>())
            .Returns(new EpRegistrationResult(
                false,
                "One execution provider failed.",
                ["CUDA"],
                ["DMLExecutionProvider"]));
        var sdk = new SdkBootstrap(Substitute.For<IFoundryManagerFactory>(), epRegistrar);

        var exception = await Assert.ThrowsAsync<Foundry.Core.Errors.FoundryException>(
            () => sdk.DownloadAndRegisterEpsAsync(new CapturingProgress(), CancellationToken.None));

        Assert.Contains("One execution provider failed.", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Failed: DMLExecutionProvider", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Still unregistered: QNN", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CUDA")]
    [InlineData("OpenVINO")]
    [InlineData("QNN")]
    [Trait("Category", "Unit")]
    public async Task DownloadAndRegisterEps_Parameterless_ResultFailure_Throws(string unknownEpName)
    {
        var epRegistrar = Substitute.For<IEpRegistrar>();
        epRegistrar.DiscoverEpsAsync(Arg.Any<CancellationToken>())
            .Returns(Array.Empty<EpDescriptor>(), Array.Empty<EpDescriptor>());
        epRegistrar.DownloadAndRegisterEpsAsync(Arg.Any<CancellationToken>())
            .Returns(new EpRegistrationResult(
                false,
                "Execution provider discovery failed.",
                [],
                [unknownEpName]));
        var sdk = new SdkBootstrap(Substitute.For<IFoundryManagerFactory>(), epRegistrar);

        var exception = await Assert.ThrowsAsync<Foundry.Core.Errors.FoundryException>(
            () => sdk.DownloadAndRegisterEpsAsync(new CapturingProgress(), CancellationToken.None));

        Assert.Contains("Execution provider discovery failed.", exception.Message, StringComparison.Ordinal);
        Assert.Contains($"Failed: {unknownEpName}", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DownloadAndRegisterEps_Parameterless_UnattributedFailure_Throws()
    {
        var epRegistrar = Substitute.For<IEpRegistrar>();
        epRegistrar.DiscoverEpsAsync(Arg.Any<CancellationToken>())
            .Returns(Array.Empty<EpDescriptor>(), Array.Empty<EpDescriptor>());
        epRegistrar.DownloadAndRegisterEpsAsync(Arg.Any<CancellationToken>())
            .Returns(new EpRegistrationResult(false, "Global registration failure.", [], []));
        var sdk = new SdkBootstrap(Substitute.For<IFoundryManagerFactory>(), epRegistrar);

        var exception = await Assert.ThrowsAsync<Foundry.Core.Errors.FoundryException>(
            () => sdk.DownloadAndRegisterEpsAsync(new CapturingProgress(), CancellationToken.None));

        Assert.Contains("Global registration failure.", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DownloadAndRegisterEps_Parameterless_ResultSuccessButProviderBecomesUnregistered_Throws()
    {
        var epRegistrar = Substitute.For<IEpRegistrar>();
        epRegistrar.DiscoverEpsAsync(Arg.Any<CancellationToken>()).Returns(
            new EpDescriptor[] { new("CUDA", IsRegistered: true) },
            new EpDescriptor[] { new("CUDA", IsRegistered: false) });
        epRegistrar.DownloadAndRegisterEpsAsync(Arg.Any<CancellationToken>())
            .Returns(new EpRegistrationResult(true, "Already registered.", ["CUDA"], []));
        var sdk = new SdkBootstrap(Substitute.For<IFoundryManagerFactory>(), epRegistrar);

        var exception = await Assert.ThrowsAsync<Foundry.Core.Errors.FoundryException>(
            () => sdk.DownloadAndRegisterEpsAsync(new CapturingProgress(), CancellationToken.None));

        Assert.Contains("Still unregistered: CUDA", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CUDAExecutionProvider", true)]
    [InlineData("CUDA", true)]
    [InlineData("CUDAExecutionProvider", false)]
    [InlineData("CUDA", false)]
    [InlineData("OpenVINOExecutionProvider", true)]
    [InlineData("OpenVINO", true)]
    [InlineData("OpenVINOExecutionProvider", false)]
    [InlineData("OpenVINO", false)]
    [InlineData("DMLExecutionProvider", true)]
    [InlineData("DMLExecutionProvider", false)]
    [InlineData("FutureExecutionProvider", true)]
    [InlineData("FutureExecutionProvider", false)]
    [InlineData("CPUExecutionProvider", true)]
    [Trait("Category", "Unit")]
    public async Task DownloadAndRegisterEps_RequestedReportedFailure_AllowsFallback(
        string epName,
        bool targeted)
    {
        var epRegistrar = Substitute.For<IEpRegistrar>();
        epRegistrar.DiscoverEpsAsync(Arg.Any<CancellationToken>()).Returns(
            new EpDescriptor[]
            {
                new(epName, IsRegistered: !targeted),
                new("QNN", IsRegistered: true),
                new("DML", IsRegistered: true),
            },
            new EpDescriptor[]
            {
                new(epName, IsRegistered: false),
                new("QNN", IsRegistered: true),
                new("DML", IsRegistered: true),
            });
        var result = new EpRegistrationResult(
            false, "Execution provider registration failed.", ["QNN", "DML"], [epName]);
        epRegistrar.DownloadAndRegisterEpsAsync(
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Action<string, double>>(),
                Arg.Any<CancellationToken>())
            .Returns(result);
        epRegistrar.DownloadAndRegisterEpsAsync(Arg.Any<CancellationToken>())
            .Returns(result);
        var logger = Substitute.For<ILogger<SdkBootstrap>>();
        var sdk = new SdkBootstrap(Substitute.For<IFoundryManagerFactory>(), epRegistrar, logger);
        var progress = new CapturingProgress();

        // A reported provider failure must not prevent startup, even when
        // the provider remains absent on rediscovery.
        await sdk.DownloadAndRegisterEpsAsync(progress, CancellationToken.None);

        await epRegistrar.Received(2).DiscoverEpsAsync(CancellationToken.None);
        if (targeted)
        {
            await epRegistrar.Received(1).DownloadAndRegisterEpsAsync(
                Arg.Is<IReadOnlyList<string>>(names => names.Count == 1 && names[0] == epName),
                Arg.Any<Action<string, double>>(),
                CancellationToken.None);
            await epRegistrar.DidNotReceive().DownloadAndRegisterEpsAsync(Arg.Any<CancellationToken>());
        }
        else
        {
            await epRegistrar.Received(1).DownloadAndRegisterEpsAsync(CancellationToken.None);
            await epRegistrar.DidNotReceive().DownloadAndRegisterEpsAsync(
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Action<string, double>>(),
                Arg.Any<CancellationToken>());
        }

        var epList = Assert.Single(progress.Events, e => e.Kind == "ep-list");
        Assert.Equal(targeted ? new[] { epName } : Array.Empty<string>(), epList.EpNames);
        var warning = Assert.Single(logger.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(ILogger.Log));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, warning.GetArguments()[0]);
        var message = warning.GetArguments()[2]?.ToString();
        Assert.Contains($"Failed: {epName}", message, StringComparison.Ordinal);
        Assert.Contains($"Still unregistered: {epName}", message, StringComparison.Ordinal);
        Assert.Contains("available execution providers can still be used", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Unit")]
    public async Task DownloadAndRegisterEps_RequestedProviderMissingAfterFailure_AllowsFallback(bool targeted)
    {
        const string epName = "FutureExecutionProvider";
        var epRegistrar = Substitute.For<IEpRegistrar>();
        epRegistrar.DiscoverEpsAsync(Arg.Any<CancellationToken>()).Returns(
            new EpDescriptor[] { new(epName, IsRegistered: !targeted) },
            new EpDescriptor[] { new(epName, IsRegistered: false) });
        var result = new EpRegistrationResult(false, "Registration failed.", [], []);
        epRegistrar.DownloadAndRegisterEpsAsync(
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Action<string, double>>(),
                Arg.Any<CancellationToken>())
            .Returns(result);
        epRegistrar.DownloadAndRegisterEpsAsync(Arg.Any<CancellationToken>()).Returns(result);
        var logger = Substitute.For<ILogger<SdkBootstrap>>();
        var sdk = new SdkBootstrap(Substitute.For<IFoundryManagerFactory>(), epRegistrar, logger);

        await sdk.DownloadAndRegisterEpsAsync(new CapturingProgress(), CancellationToken.None);

        var warning = Assert.Single(logger.ReceivedCalls(), call => call.GetMethodInfo().Name == nameof(ILogger.Log));
        Assert.Equal(Microsoft.Extensions.Logging.LogLevel.Warning, warning.GetArguments()[0]);
        var message = warning.GetArguments()[2]?.ToString();
        Assert.Contains("Registration failed.", message, StringComparison.Ordinal);
        Assert.Contains($"Still unregistered: {epName}", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("CUDA", "OpenVINO", true)]
    [InlineData("CUDAExecutionProvider", "OpenVINOExecutionProvider", false)]
    [Trait("Category", "Unit")]
    public async Task DownloadAndRegisterEps_KnownCudaAndOpenVinoReportedFailure_AllowsFallback(
        string cudaName, string openVinoName, bool targeted)
    {
        var epRegistrar = Substitute.For<IEpRegistrar>();
        epRegistrar.DiscoverEpsAsync(Arg.Any<CancellationToken>()).Returns(
            new EpDescriptor[]
            {
                new(cudaName, IsRegistered: !targeted),
                new(openVinoName, IsRegistered: !targeted),
            },
            new EpDescriptor[]
            {
                new(cudaName, IsRegistered: false),
                new(openVinoName, IsRegistered: false),
            });
        var result = new EpRegistrationResult(false, "Some EPs failed.", [], [cudaName, openVinoName]);
        epRegistrar.DownloadAndRegisterEpsAsync(
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Action<string, double>>(),
                Arg.Any<CancellationToken>())
            .Returns(result);
        epRegistrar.DownloadAndRegisterEpsAsync(Arg.Any<CancellationToken>()).Returns(result);
        var sdk = new SdkBootstrap(Substitute.For<IFoundryManagerFactory>(), epRegistrar);

        await sdk.DownloadAndRegisterEpsAsync(new CapturingProgress(), CancellationToken.None);

        await epRegistrar.Received(2).DiscoverEpsAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData("CUDAExecutionProvider")]
    [InlineData("CUDA")]
    [InlineData("OpenVINOExecutionProvider")]
    [InlineData("OpenVINO")]
    [Trait("Category", "Unit")]
    public async Task DownloadAndRegisterEps_MixedRequestedProvidersReportedFailure_AllowsFallback(string epName)
    {
        var epRegistrar = Substitute.For<IEpRegistrar>();
        var descriptors = new EpDescriptor[]
        {
            new(epName, IsRegistered: false),
            new("QNN", IsRegistered: false),
            new("DML", IsRegistered: true),
        };
        epRegistrar.DiscoverEpsAsync(Arg.Any<CancellationToken>())
            .Returns(descriptors, descriptors);
        epRegistrar.DownloadAndRegisterEpsAsync(
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Action<string, double>>(),
                Arg.Any<CancellationToken>())
            .Returns(new EpRegistrationResult(
                false, "Some execution providers failed.", ["DML"], [epName, "QNN"]));
        var sdk = new SdkBootstrap(Substitute.For<IFoundryManagerFactory>(), epRegistrar);

        await sdk.DownloadAndRegisterEpsAsync(new CapturingProgress(), CancellationToken.None);

        await epRegistrar.Received(2).DiscoverEpsAsync(CancellationToken.None);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Unit")]
    public async Task DownloadAndRegisterEps_SdkRegistrationCanceled_PropagatesCancellation(bool targeted)
    {
        using var cancellation = new CancellationTokenSource();
        var epRegistrar = Substitute.For<IEpRegistrar>();
        epRegistrar.DiscoverEpsAsync(cancellation.Token)
            .Returns(new EpDescriptor[] { new("CUDA", IsRegistered: !targeted) });
        epRegistrar.DownloadAndRegisterEpsAsync(
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Action<string, double>>(),
                cancellation.Token)
            .Returns(_ =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<EpRegistrationResult>(cancellation.Token);
            });
        epRegistrar.DownloadAndRegisterEpsAsync(cancellation.Token)
            .Returns(_ =>
            {
                cancellation.Cancel();
                return Task.FromCanceled<EpRegistrationResult>(cancellation.Token);
            });
        var sdk = new SdkBootstrap(Substitute.For<IFoundryManagerFactory>(), epRegistrar);

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => sdk.DownloadAndRegisterEpsAsync(new CapturingProgress(), cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        await epRegistrar.Received(1).DiscoverEpsAsync(cancellation.Token);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Unit")]
    public async Task DownloadAndRegisterEps_SdkRegistrationThrows_PropagatesException(bool targeted)
    {
        var epRegistrar = Substitute.For<IEpRegistrar>();
        epRegistrar.DiscoverEpsAsync(Arg.Any<CancellationToken>())
            .Returns(new EpDescriptor[] { new("CUDA", IsRegistered: !targeted) });
        var expected = new InvalidOperationException("CUDA SDK registration threw.");
        epRegistrar.DownloadAndRegisterEpsAsync(
                Arg.Any<IReadOnlyList<string>>(),
                Arg.Any<Action<string, double>>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromException<EpRegistrationResult>(expected));
        epRegistrar.DownloadAndRegisterEpsAsync(Arg.Any<CancellationToken>())
            .Returns(Task.FromException<EpRegistrationResult>(expected));
        var sdk = new SdkBootstrap(Substitute.For<IFoundryManagerFactory>(), epRegistrar);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => sdk.DownloadAndRegisterEpsAsync(new CapturingProgress(), CancellationToken.None));

        Assert.Same(expected, exception);
        await epRegistrar.Received(1).DiscoverEpsAsync(CancellationToken.None);
    }

    private sealed class CapturingProgress : IProgress<DaemonStartupEvent>
    {
        public List<DaemonStartupEvent> Events { get; } = new();

        public void Report(DaemonStartupEvent value) => Events.Add(value);
    }
}
