// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Cli.Commands.Diagnostics;
using Foundry.Cli.Output;
using Foundry.Core.Config;
using Foundry.Core.Daemon;
using Foundry.Core.Errors;
using Foundry.Core.Output;
using Foundry.Core.Platform;
using Foundry.Core.Sdk;
using Foundry.Core.Sdk.Dtos;
using Foundry.Core.Services;
using Foundry.Core.Versioning;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Spectre.Console;
using Spectre.Console.Testing;
using Foundry.Cli.Tests.Commands.Server;

namespace Foundry.Cli.Tests.Commands.Diagnostics;

[Trait("Category", "Unit")]
[Collection(nameof(ServerEnvCollection))]
public sealed class DiagnosticsCommandTests
{
    [Fact]
    public async Task Status_Text_RendersFiveSectionsAndWarnings()
    {
        var platform = new CapturingPlatformService
        {
            Gpu = new GpuInfo(new[] { new GpuDeviceInfo("Adreno X1", "Qualcomm", null) }),
        };

        var (exit, console, _, _) = await InvokeAsync(["status"], platform: platform);

        Assert.Equal(0, exit);
        Assert.Contains("System", console.Output);
        Assert.Contains("Service", console.Output);
        Assert.Contains("Models", console.Output);
        Assert.Contains("Connectivity", console.Output);
        Assert.Contains("Warnings", console.Output);
        Assert.Contains("Qualcomm Adreno", console.Output);
        Assert.DoesNotContain("GPU/NPU utilization", console.Output);
        Assert.DoesNotContain("Diagnostic", console.Output);
    }

    [Fact]
    public async Task Status_Text_RendersFailureDiagnosticOnlyWhenPresent()
    {
        var server = Server(DaemonState.Failed, "SDK failed to initialize.");

        var (exit, console, _, _) = await InvokeAsync(["status"], server: server);

        Assert.Equal(0, exit);
        Assert.Contains("Failure diagnostic", console.Output);
        Assert.Contains("SDK failed to initialize.", console.Output);
    }

    [Fact]
    public async Task Status_Copy_CopiesMarkdown()
    {
        var platform = new CapturingPlatformService();

        var (exit, _, _, _) = await InvokeAsync(["status", "--copy"], platform: platform);

        Assert.Equal(0, exit);
        Assert.Contains("## System", platform.CopiedText);
        Assert.Contains("## Connectivity", platform.CopiedText);
    }

    [Fact]
    public async Task Status_Copy_Json_ReportsClipboardSideEffect()
    {
        var platform = new CapturingPlatformService();

        var (exit, _, writer, _) = await InvokeAsync(["--output", "json", "status", "--copy"], platform: platform);

        Assert.Equal(0, exit);
        Assert.Contains("## System", platform.CopiedText);
        using var doc = JsonDocument.Parse(writer.ToString());
        Assert.True(doc.RootElement.GetProperty("copiedToClipboard").GetBoolean());
    }

    [Fact]
    public async Task Status_WhenDiskInfoFails_EmitsWarning()
    {
        var platform = new CapturingPlatformService { DiskException = new ArgumentException("bad cache path") };

        var (exit, console, _, _) = await InvokeAsync(["status"], platform: platform);

        Assert.Equal(0, exit);
        Assert.Contains("Unable to query disk information", console.Output);
    }

    [Fact]
    public async Task Status_Json_IncludesServiceAndModelCounts()
    {
        var (exit, _, writer, _) = await InvokeAsync(["--output", "json", "status"]);

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(writer.ToString());
        var root = doc.RootElement;
        Assert.Equal("ready", root.GetProperty("service").GetProperty("state").GetString());
        Assert.Equal(3, root.GetProperty("models").GetProperty("available").GetInt32());
        Assert.Equal(1, root.GetProperty("models").GetProperty("loaded").GetInt32());
        Assert.Equal(1, root.GetProperty("models").GetProperty("cached").GetInt32());
        Assert.False(root.GetProperty("service").TryGetProperty("sdkVersion", out _));
        Assert.True(root.GetProperty("connectivity").GetProperty("localServiceReachable").GetBoolean());
        Assert.True(root.GetProperty("connectivity").GetProperty("modelRegistryReachable").GetBoolean());
    }

    [Fact]
    public async Task Status_Text_IncludesSdkRuntimeAndOrtPackageVersions()
    {
        using var home = new FoundryHomeScope();
        await WriteVersionedDiscoveryAsync(home.Home);

        var (exit, console, _, _) = await InvokeAsync(["status"]);

        Assert.Equal(0, exit);
        Assert.Contains("Foundry Local SDK package", console.Output);
        Assert.Contains("Foundry Local Runtime package", console.Output);
        Assert.Contains("1.2.3", console.Output);
        Assert.Contains("ONNX Runtime package", console.Output);
        Assert.Contains("1.17.0", console.Output);
        Assert.Contains("ONNX Runtime GenAI package", console.Output);
        Assert.Contains("0.6.0", console.Output);
    }

    [Fact]
    public async Task Status_Json_IncludesCanonicalAndLegacyVersionFields()
    {
        using var home = new FoundryHomeScope();
        await WriteVersionedDiscoveryAsync(home.Home);

        var (exit, _, writer, _) = await InvokeAsync(["--output", "json", "status"]);

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(writer.ToString());
        var service = doc.RootElement.GetProperty("service");
        Assert.Equal("9.8.7", service.GetProperty("daemonVersion").GetString());
        Assert.Equal(1, service.GetProperty("protocolVersion").GetInt32());
        Assert.Equal("1.2.3", service.GetProperty("sdkPackageVersion").GetString());
        Assert.Equal("4.5.6", service.GetProperty("runtimePackageVersion").GetString());
        Assert.Equal("1.17.0", service.GetProperty("ortPackageVersion").GetString());
        Assert.Equal("0.6.0", service.GetProperty("ortGenAiPackageVersion").GetString());
        Assert.Equal("4.5.6-native", service.GetProperty("nativeRuntimeVersion").GetString());
        Assert.Equal("1.17.0-native", service.GetProperty("nativeOrtVersion").GetString());
        Assert.Equal("1.2.3", service.GetProperty("foundryLocalSdkVersion").GetString());
        Assert.Equal("4.5.6", service.GetProperty("foundryLocalRuntimeVersion").GetString());
        Assert.Equal("4.5.6", service.GetProperty("foundryLocalCoreVersion").GetString());
        Assert.Equal("1.17.0", service.GetProperty("ortVersion").GetString());
        Assert.Equal("0.6.0", service.GetProperty("ortGenAiVersion").GetString());
    }

    [Fact]
    public async Task Status_Json_ExposesDistinctSdkAndRuntimeVersionsAndKeepsCoreCompatibilityAlias()
    {
        using var home = new FoundryHomeScope();
        var discovery = new DaemonDiscoveryInfo(
            ProcessId: 12345,
            WebUrls: new[] { "http://127.0.0.1:5273" },
            ProtocolVersion: 1,
            DaemonVersion: "0.12.1",
            PackageVersion: "0.12.1",
            SdkVersion: "2.0.1",
            StartedAt: DateTimeOffset.UtcNow,
            LogFile: "foundrylocald.log",
            SdkPackageVersion: "2.0.1",
            RuntimePackageVersion: "2.0.1",
            OrtPackageVersion: "1.28.0",
            OrtGenAiPackageVersion: "0.15.2",
            NativeRuntimeVersion: null,
            NativeOrtVersion: null,
            FoundryLocalCoreVersion: "2.0.1");
        await DaemonDiscoveryFile.WriteAsync(
            Path.Combine(home.Home, DaemonPaths.DiscoveryFileName),
            discovery);

        var (exit, _, writer, _) = await InvokeAsync(["--output", "json", "status"]);

        Assert.Equal(0, exit);
        using var document = JsonDocument.Parse(writer.ToString());
        var service = document.RootElement.GetProperty("service");
        Assert.Equal("2.0.1", service.GetProperty("sdkPackageVersion").GetString());
        Assert.Equal("2.0.1", service.GetProperty("runtimePackageVersion").GetString());
        Assert.Equal("2.0.1", service.GetProperty("foundryLocalSdkVersion").GetString());
        Assert.Equal("2.0.1", service.GetProperty("foundryLocalRuntimeVersion").GetString());
        Assert.Equal("2.0.1", service.GetProperty("foundryLocalCoreVersion").GetString());
    }

    [Fact]
    public async Task Status_Json_WhenDaemonRunsWithoutNativeEvidence_OmitsCanonicalNativeVersions()
    {
        using var home = new FoundryHomeScope();
        var discovery = new DaemonDiscoveryInfo(
            ProcessId: 12345,
            WebUrls: new[] { "http://127.0.0.1:5273" },
            ProtocolVersion: 1,
            DaemonVersion: "0.12.1",
            PackageVersion: "0.12.1",
            SdkVersion: "2.0.1",
            StartedAt: DateTimeOffset.UtcNow,
            LogFile: "foundrylocald.log",
            SdkPackageVersion: "2.0.1",
            RuntimePackageVersion: "2.0.1",
            OrtPackageVersion: "1.28.0",
            OrtGenAiPackageVersion: "0.15.2",
            NativeRuntimeVersion: null,
            NativeOrtVersion: null,
            // Legacy aliases are package-valued; they must not be promoted into
            // the canonical native fields.
            FoundryLocalCoreVersion: "2.0.1",
            OrtVersion: "1.28.0",
            OrtGenAiVersion: "0.15.2",
            FoundryLocalRuntimeVersion: "2.0.1");
        await DaemonDiscoveryFile.WriteAsync(
            Path.Combine(home.Home, DaemonPaths.DiscoveryFileName),
            discovery);

        var (exit, _, writer, _) = await InvokeAsync(["--output", "json", "status"]);

        Assert.Equal(0, exit);
        using var document = JsonDocument.Parse(writer.ToString());
        var service = document.RootElement.GetProperty("service");
        Assert.False(service.TryGetProperty("nativeRuntimeVersion", out _));
        Assert.False(service.TryGetProperty("nativeOrtVersion", out _));
        Assert.Equal("2.0.1", service.GetProperty("foundryLocalCoreVersion").GetString());
        Assert.Equal("1.28.0", service.GetProperty("ortVersion").GetString());
    }

    [Fact]
    public async Task Status_Json_WhenDaemonIsNotRunning_OmitsCanonicalNativeVersions()
    {
        var (exit, _, writer, _) = await InvokeAsync(
            ["--output", "json", "status"],
            server: Server(state: null));

        Assert.Equal(0, exit);
        using var document = JsonDocument.Parse(writer.ToString());
        var service = document.RootElement.GetProperty("service");
        Assert.False(service.TryGetProperty("nativeRuntimeVersion", out _));
        Assert.False(service.TryGetProperty("nativeOrtVersion", out _));
        Assert.Equal(ComponentVersionManifest.RuntimePackageVersion,
            service.GetProperty("foundryLocalCoreVersion").GetString());
    }

    [Fact]
    public async Task Status_Text_WhenNoNativeEvidence_DoesNotRenderNativeRuntimeRows()
    {
        var (exit, console, _, _) = await InvokeAsync(["status"], server: Server(state: null));

        Assert.Equal(0, exit);
        Assert.DoesNotContain("Foundry Local native runtime", console.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("ONNX Runtime native", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Status_Text_WhenNativeEvidenceExists_RendersNativeRuntimeRows()
    {
        using var home = new FoundryHomeScope();
        await WriteVersionedDiscoveryAsync(home.Home);

        var (exit, console, _, _) = await InvokeAsync(["status"]);

        Assert.Equal(0, exit);
        Assert.Contains("Foundry Local native runtime", console.Output, StringComparison.Ordinal);
        Assert.Contains("4.5.6-native", console.Output, StringComparison.Ordinal);
        Assert.Contains("ONNX Runtime native", console.Output, StringComparison.Ordinal);
        Assert.Contains("1.17.0-native", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public void ComponentVersionManifest_CanonicalNativeVersionsAreNull()
    {
        Assert.Null(Foundry.Core.Versioning.ComponentVersionManifest.NativeRuntimeVersion);
        Assert.Null(Foundry.Core.Versioning.ComponentVersionManifest.NativeOrtVersion);
        Assert.Null(Foundry.Core.Versioning.ComponentVersionManifest.FoundryLocalRuntimeNative);
        Assert.Null(Foundry.Core.Versioning.ComponentVersionManifest.OrtNative);
        Assert.Null(Foundry.Core.Versioning.ComponentVersionManifest.OrtGenAiNative);
    }

    [Fact]
    public void ComponentVersionManifest_IdentifiesTheSdkSource()
    {
#if FOUNDRY_CHECKOUT_SDK
        Assert.All(new[]
        {
            ComponentVersionManifest.SdkPackageVersion, ComponentVersionManifest.RuntimePackageVersion,
            ComponentVersionManifest.OrtPackageVersion, ComponentVersionManifest.OrtGenAiPackageVersion,
        }, version => Assert.Equal("checkout", version));
#else
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Directory.Packages.props")))
        {
            root = root.Parent;
        }

        Assert.NotNull(root);
        var packages = System.Xml.Linq.XDocument.Load(Path.Combine(root.FullName, "Directory.Packages.props"))
            .Descendants("PackageVersion")
            .ToDictionary(
                element => (string)element.Attribute("Include")!,
                element => (string)element.Attribute("Version")!);

        Assert.Equal(ComponentVersionManifest.SdkPackageVersion, packages["Microsoft.AI.Foundry.Local"]);
        Assert.Equal(ComponentVersionManifest.RuntimePackageVersion, packages["Microsoft.AI.Foundry.Local.Runtime"]);
        Assert.Equal(ComponentVersionManifest.OrtPackageVersion, packages["Microsoft.ML.OnnxRuntime"]);
        Assert.Equal(ComponentVersionManifest.OrtGenAiPackageVersion, packages["Microsoft.ML.OnnxRuntimeGenAI.Foundry"]);
#endif
    }

    [Fact]
    public async Task Status_Json_WhenDaemonIsNotRunning_UsesBundledPackageVersions()
    {
        var (exit, _, writer, _) = await InvokeAsync(
            ["--output", "json", "status"],
            server: Server(state: null));

        Assert.Equal(0, exit);
        using var document = JsonDocument.Parse(writer.ToString());
        var service = document.RootElement.GetProperty("service");
        Assert.Equal(ComponentVersionManifest.SdkPackageVersion, service.GetProperty("sdkPackageVersion").GetString());
        Assert.Equal(ComponentVersionManifest.RuntimePackageVersion, service.GetProperty("runtimePackageVersion").GetString());
        Assert.Equal(ComponentVersionManifest.OrtPackageVersion, service.GetProperty("ortPackageVersion").GetString());
        Assert.Equal(ComponentVersionManifest.OrtGenAiPackageVersion, service.GetProperty("ortGenAiPackageVersion").GetString());
        Assert.Equal(ComponentVersionManifest.SdkPackageVersion, service.GetProperty("foundryLocalSdkVersion").GetString());
        Assert.Equal(ComponentVersionManifest.RuntimePackageVersion, service.GetProperty("foundryLocalRuntimeVersion").GetString());
    }

    [Fact]
    public async Task Status_WhenDaemonNotRunning_IncludesBundledRuntimeVersions()
    {
        var server = Server(state: null);

        var (exit, console, _, _) = await InvokeAsync(["status"], server: server);

        Assert.Equal(0, exit);
        Assert.Contains("Foundry Local SDK package", console.Output);
        Assert.Contains("Foundry Local Runtime package", console.Output);
        Assert.Contains(ComponentVersionManifest.SdkPackageVersion, console.Output);
        Assert.Contains(ComponentVersionManifest.RuntimePackageVersion, console.Output);
        Assert.Contains("ONNX Runtime package", console.Output);
        Assert.Contains(ComponentVersionManifest.OrtPackageVersion, console.Output);
        Assert.Contains("ONNX Runtime GenAI package", console.Output);
        Assert.Contains(ComponentVersionManifest.OrtGenAiPackageVersion, console.Output);
    }

    [Fact]
    public async Task Status_WhenDaemonNotRunning_DoesNotQueryCatalog()
    {
        var server = Server(state: null);
        var catalog = Substitute.For<IModelCatalogService>();

        var (exit, _, writer, _) = await InvokeAsync(["--output", "json", "status"], server: server, catalog: catalog);

        Assert.Equal(0, exit);
        await catalog.DidNotReceive().ListVariantsAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().ListLoadedAsync(Arg.Any<CancellationToken>());
        await catalog.DidNotReceive().ListCachedAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>());
        using var doc = JsonDocument.Parse(writer.ToString());
        var root = doc.RootElement;
        Assert.Equal("not_running", root.GetProperty("service").GetProperty("state").GetString());
        Assert.False(root.GetProperty("connectivity").GetProperty("localServiceReachable").GetBoolean());
        Assert.False(root.GetProperty("connectivity").TryGetProperty("modelRegistryReachable", out _));
        Assert.False(root.GetProperty("models").TryGetProperty("available", out _));
        Assert.False(root.GetProperty("models").TryGetProperty("loaded", out _));
        Assert.False(root.GetProperty("models").TryGetProperty("cached", out _));
    }

    [Fact]
    public async Task Status_Text_WhenNpuDetected_RendersNpuRow()
    {
        var platform = new CapturingPlatformService
        {
            Npu = new NpuInfo(new[] { new NpuDeviceInfo("Qualcomm(R) Hexagon(TM) NPU", "Qualcomm Technologies, Inc.") }),
        };

        var (exit, console, _, _) = await InvokeAsync(["status"], platform: platform);

        Assert.Equal(0, exit);
        Assert.Contains("NPU", console.Output);
        Assert.Contains("Hexagon", console.Output);
    }

    [Fact]
    public async Task Status_Text_WhenNoNpuDetected_OmitsNpuRow()
    {
        var platform = new CapturingPlatformService();

        var (exit, console, _, _) = await InvokeAsync(["status"], platform: platform);

        Assert.Equal(0, exit);
        // The NPU row should not appear at all on hosts without an NPU.
        // Use a column-aware check: search for "│ NPU " (Spectre table cell)
        // rather than the bare token to avoid false positives from "GPU/NPU".
        Assert.DoesNotContain("│ NPU ", console.Output);
    }

    [Fact]
    public async Task Status_Json_AlwaysIncludesNpusArray()
    {
        var platform = new CapturingPlatformService
        {
            Npu = new NpuInfo(new[] { new NpuDeviceInfo("Intel(R) AI Boost", "Intel") }),
        };

        var (exit, _, writer, _) = await InvokeAsync(["--output", "json", "status"], platform: platform);

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(writer.ToString());
        var npus = doc.RootElement.GetProperty("system").GetProperty("npus");
        Assert.Equal(JsonValueKind.Array, npus.ValueKind);
        Assert.Equal(1, npus.GetArrayLength());
        Assert.Equal("Intel(R) AI Boost", npus[0].GetProperty("name").GetString());
        Assert.Equal("Intel", npus[0].GetProperty("vendor").GetString());
    }

    [Fact]
    public async Task Status_WhenDaemonNotRunning_OmitsUnknownRows()
    {
        var server = Server(state: null);

        var (exit, console, _, _) = await InvokeAsync(["status"], server: server);

        Assert.Equal(0, exit);
        // The daemon is stopped, so model counts and registry reachability are
        // unknown — those rows should be suppressed rather than displayed as
        // "unknown". With all three Models rows hidden, the entire Models
        // section disappears from the table.
        Assert.DoesNotContain("unknown", console.Output);
        Assert.DoesNotContain("Available variants", console.Output);
        Assert.DoesNotContain("Loaded", console.Output);
        Assert.DoesNotContain("Cached", console.Output);
        Assert.DoesNotContain("Model registry", console.Output);
        Assert.DoesNotContain("Web URLs", console.Output);
        // The service state row still renders so users know why fields are missing.
        Assert.Contains("Not running", console.Output);
        Assert.Contains("Not reachable", console.Output);
    }

    [Fact]
    public async Task Status_Copy_WhenDaemonNotRunning_OmitsModelsSectionFromMarkdown()
    {
        var platform = new CapturingPlatformService();
        var server = Server(state: null);

        var (exit, _, _, _) = await InvokeAsync(["status", "--copy"], server: server, platform: platform);

        Assert.Equal(0, exit);
        Assert.NotNull(platform.CopiedText);
        Assert.DoesNotContain("## Models", platform.CopiedText);
        Assert.DoesNotContain("Available variants", platform.CopiedText);
        Assert.DoesNotContain("Model registry", platform.CopiedText);
    }

    [Fact]
    public async Task Report_PreviewsLocallyByDefault()
    {
        var platform = new CapturingPlatformService();

        var (exit, console, _, _) = await InvokeAsync(["report"], platform: platform);

        Assert.Equal(0, exit);
        Assert.Contains("## Diagnostics", console.Output);
        Assert.Null(platform.OpenedUrl);
        Assert.Null(platform.CopiedText);
    }

    [Fact]
    public async Task Report_CopyAndOpen_KeepDiagnosticsOutOfTheUrl()
    {
        var platform = new CapturingPlatformService();
        var server = Server(DaemonState.Failed, "private failure details");

        var (exit, _, writer, _) = await InvokeAsync(
            ["--output", "json", "report", "--copy", "--open"], server: server, platform: platform);

        Assert.Equal(0, exit);
        Assert.Equal("https://github.com/microsoft/Foundry-Local/issues/new", platform.OpenedUrl);
        Assert.NotNull(platform.CopiedText);
        Assert.DoesNotContain("private failure details", platform.CopiedText);
        using var doc = JsonDocument.Parse(writer.ToString());
        Assert.Equal(platform.CopiedText, doc.RootElement.GetProperty("body").GetString());
        Assert.Equal(platform.OpenedUrl, doc.RootElement.GetProperty("url").GetString());
        Assert.True(doc.RootElement.GetProperty("openedBrowser").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("copiedToClipboard").GetBoolean());
    }

    [Fact]
    public void Report_TemplateContainsStructuredDiagnostics()
    {
        var report = SampleReport();

        var body = DiagnosticsFormatting.ToIssueBody(report);
        var local = DiagnosticsFormatting.ToMarkdown(report);

        Assert.Contains("## Problem", body);
        Assert.Contains("## Diagnostics", body);
        Assert.Contains("## System", body);
        Assert.Contains("Windows", body);
        foreach (var detail in new[] { report.System.DiskPath, report.Service.WebUrls[0], report.Warnings[0] })
        {
            Assert.DoesNotContain(detail, body);
            Assert.Contains(detail, local);
        }
    }

    [Fact]
    public async Task Status_Copy_WhenClipboardUnavailable_RendersUniformErrorEnvelope()
    {
        var platform = new CapturingPlatformService
        {
            ClipboardException = new PlatformNotSupportedException("No clipboard helper found."),
        };

        var (exit, _, writer, _) = await InvokeAsync(["--output", "json", "status", "--copy"], platform: platform);

        Assert.NotEqual(0, exit);
        using var doc = JsonDocument.Parse(writer.ToString());
        var err = doc.RootElement.GetProperty("error");
        Assert.Equal("INVALID_ARGUMENT", err.GetProperty("code").GetString());
        Assert.Equal(Foundry.Core.Platform.ClipboardErrors.UnavailableMessage, err.GetProperty("message").GetString());
        Assert.Equal(Foundry.Core.Platform.ClipboardErrors.BuildHint(), err.GetProperty("hint").GetString());
    }

    [Fact]
    public async Task Report_CopyWhenClipboardUnavailable_RendersUniformErrorEnvelope()
    {
        var platform = new CapturingPlatformService
        {
            ClipboardException = new PlatformNotSupportedException("No clipboard helper found."),
        };
        var (exit, _, writer, _) = await InvokeAsync(
            ["--output", "json", "report", "--copy", "--open"], platform: platform);

        Assert.NotEqual(0, exit);
        Assert.Null(platform.OpenedUrl);
        using var doc = JsonDocument.Parse(writer.ToString());
        var err = doc.RootElement.GetProperty("error");
        Assert.Equal("INVALID_ARGUMENT", err.GetProperty("code").GetString());
        Assert.Equal(Foundry.Core.Platform.ClipboardErrors.UnavailableMessage, err.GetProperty("message").GetString());
        Assert.Equal(Foundry.Core.Platform.ClipboardErrors.BuildHint(), err.GetProperty("hint").GetString());
    }

    private static async Task<(int ExitCode, TestConsole Console, StringWriter Writer, CapturingPlatformService Platform)> InvokeAsync(
        string[] args,
        IServerService? server = null,
        IModelCatalogService? catalog = null,
        CapturingPlatformService? platform = null)
    {
        var console = new TestConsole();
        console.Profile.Width = 200;
        var writer = new StringWriter();
        var paths = Substitute.For<IConfigPathProvider>();
        paths.ConfigDirectory.Returns(Path.Combine(Path.GetTempPath(), "foundry-diag-tests"));
        paths.ConfigFilePath.Returns(Path.Combine(paths.ConfigDirectory, "config.json"));
        platform ??= new CapturingPlatformService();
        server ??= Server();
        catalog ??= Catalog();
        var version = Substitute.For<IVersionService>();
        version.GetVersion().Returns("9.8.7");

        Func<OutputMode, ServiceProvider> factory = mode =>
        {
            var services = new ServiceCollection();
            services.AddSingleton<IAnsiConsole>(console);
            services.AddSingleton<IOutputRenderer>(_ => mode == OutputMode.Json
                ? new JsonRenderer(writer)
                : new TextRenderer(console, writer));
            services.AddSingleton<IPlatformService>(platform);
            services.AddSingleton(server);
            services.AddSingleton(catalog);
            services.AddSingleton(paths);
            services.AddSingleton<IConfigService>(new ConfigService(paths));
            services.AddSingleton(version);
            return services.BuildServiceProvider();
        };

        var exit = await Program.InvokeAsync(args, writer, Program.BuildRootCommand(factory));
        return (exit, console, writer, platform);
    }

    private static IServerService Server(DaemonState? state = DaemonState.Ready, string? diagnostic = null)
    {
        var server = Substitute.For<IServerService>();
        server.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(new ServerStatus
        {
            State = state,
            Running = state == DaemonState.Ready,
            Diagnostic = diagnostic,
            Urls = state == DaemonState.Ready ? new[] { "http://127.0.0.1:5273" } : Array.Empty<string>(),
        });
        return server;
    }

    private static IModelCatalogService Catalog()
    {
        var catalog = Substitute.For<IModelCatalogService>();
        catalog.ListAsync(Arg.Any<CancellationToken>()).Returns(new[] { Item("phi"), Item("qwen") });
        catalog.ListVariantsAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(new[]
        {
            Variant("phi", "cpu"),
            Variant("phi", "gpu"),
            Variant("qwen", "cpu"),
        });
        catalog.ListLoadedAsync(Arg.Any<CancellationToken>()).Returns(new[] { Item("phi") });
        catalog.ListCachedAsync(cancellationToken: Arg.Any<CancellationToken>()).Returns(new[] { Item("phi") });
        return catalog;
    }

    private static ModelListItem Item(string alias) => new()
    {
        Alias = alias,
        Id = alias,
        DisplayName = alias,
        Type = ModelType.Chat,
        Device = DeviceKind.Cpu,
        Cached = true,
    };

    private static ModelVariantRow Variant(string alias, string variantName) => new()
    {
        Alias = alias,
        VariantName = variantName,
        VariantId = alias + "-" + variantName,
        Type = ModelType.Chat,
        Device = DeviceKind.Cpu,
        Cached = true,
    };

    private static DiagnosticsReport SampleReport() => new()
    {
        System = new SystemDiagnosticsSection
        {
            OperatingSystem = "Windows",
            Architecture = "X64",
            DotNet = ".NET 9.0",
            Cpu = "Test CPU",
            LogicalCores = 8,
            TotalMemoryBytes = 16L * 1024 * 1024 * 1024,
            AvailableMemoryBytes = 8L * 1024 * 1024 * 1024,
            DiskPath = "C:\\",
            DiskTotalBytes = 512L * 1024 * 1024 * 1024,
            DiskFreeBytes = 100L * 1024 * 1024 * 1024,
            Gpus = new[] { new GpuDiagnosticsItem { Name = "Test GPU" } },
        },
        Service = new ServiceDiagnosticsSection
        {
            State = "ready",
            Ready = true,
            WebUrls = new[] { "http://127.0.0.1:5273" },
            CliVersion = "1.2.3",
        },
        Models = new ModelDiagnosticsSection { Available = 2, Loaded = 1, Cached = 1 },
        Connectivity = new ConnectivityDiagnosticsSection { LocalServiceReachable = true, ModelRegistryReachable = true },
        Warnings = new[] { "phi warning" },
    };

    private static Task WriteVersionedDiscoveryAsync(string home)
    {
        var discovery = new DaemonDiscoveryInfo(
            ProcessId: 12345,
            WebUrls: new[] { "http://127.0.0.1:5273" },
            ProtocolVersion: 1,
            DaemonVersion: "9.8.7",
            PackageVersion: "9.8.7",
            SdkVersion: "1.2.3",
            StartedAt: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            LogFile: "foundrylocald.log",
            SdkPackageVersion: "1.2.3",
            RuntimePackageVersion: "4.5.6",
            OrtPackageVersion: "1.17.0",
            OrtGenAiPackageVersion: "0.6.0",
            NativeRuntimeVersion: "4.5.6-native",
            NativeOrtVersion: "1.17.0-native",
            FoundryLocalCoreVersion: "4.5.6",
            OrtVersion: "1.17.0-native",
            OrtGenAiVersion: "0.6.0",
            FoundryLocalRuntimeVersion: "4.5.6");
        return DaemonDiscoveryFile.WriteAsync(
            Path.Combine(home, DaemonPaths.DiscoveryFileName),
            discovery);
    }

    private sealed class CapturingPlatformService : IPlatformService
    {
        public string? CopiedText { get; private set; }
        public string? OpenedUrl { get; private set; }
        public GpuInfo Gpu { get; set; } = new(new[] { new GpuDeviceInfo("Test GPU", "Contoso", 4L * 1024 * 1024 * 1024) });
        public NpuInfo Npu { get; set; } = new(Array.Empty<NpuDeviceInfo>());
        public Exception? DiskException { get; set; }
        public PlatformNotSupportedException? ClipboardException { get; set; }
        public string PlatformName => "Test";
        public void CopyToClipboard(string text)
        {
            if (ClipboardException is not null)
            {
                throw ClipboardException;
            }
            CopiedText = text;
        }
        public CpuInfo GetCpuInfo() => new("Test CPU", 8, 4, "X64");
        public GpuInfo GetGpuInfo() => Gpu;
        public NpuInfo GetNpuInfo() => Npu;
        public MemoryInfo GetMemoryInfo() => new(16L * 1024 * 1024 * 1024, 8L * 1024 * 1024 * 1024);
        public DiskInfo GetDiskInfo(string path) =>
            DiskException is null
                ? new(path, 512L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024)
                : throw DiskException;
        public void OpenBrowser(string url) => OpenedUrl = url;
        public void OpenFileExplorer(string path) { }
    }
}
