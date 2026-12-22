// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Text.Json;
using Foundry.Core.Config;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Gateway;
using Foundry.DaemonClient.Ipc;
using Foundry.DaemonClient.Sdk;
using Foundry.DaemonClient.Tests.Ipc;
using Foundry.DaemonClient.Tests.TestDoubles;
using NSubstitute;

namespace Foundry.DaemonClient.Tests.Sdk;

public class IpcModelCatalogServiceTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task ListAsync_DispatchesCatalogList_AfterEnsureReady()
    {
        var client = new FakeIpcClient();
        IReadOnlyList<ModelListItem> models = new List<ModelListItem>
        {
            new() { Alias = "qwen", Id = "qwen:1", DisplayName = "Qwen", },
        };
        client.EnqueueResponse<EmptyArgs, IReadOnlyList<ModelListItem>>((_, _) => models);
        var gateway = new FakeFoundryDaemonGateway(client);
        var sut = new IpcModelCatalogService(gateway);

        var actual = await sut.ListAsync();

        Assert.Same(models, actual);
        // Daemon was already listening (FakeFoundryDaemonGateway.DaemonAvailable defaults
        // to true), so the spawn-aware path stays on TryConnect and never spawns.
        Assert.Equal(1, gateway.TryConnectCount);
        Assert.Equal(0, gateway.ConnectCount);
        Assert.Equal(1, gateway.EnsureReadyCount);
        Assert.Equal("catalog.list", client.Calls[0].OpId);
        Assert.True(client.Disposed);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ListVariantsAsync_UsesListVariantsOpId()
    {
        var client = new FakeIpcClient();
        IReadOnlyList<ModelVariantRow> variants = new List<ModelVariantRow>();
        client.EnqueueResponse<CatalogListArgs, IReadOnlyList<ModelVariantRow>>((_, args) =>
        {
            Assert.False(args.IncludeCachePath);
            return variants;
        });
        var sut = new IpcModelCatalogService(new FakeFoundryDaemonGateway(client));

        var actual = await sut.ListVariantsAsync();

        Assert.Same(variants, actual);
        Assert.Equal("catalog.list-variants", client.Calls[0].OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ListCachedAsync_UsesListCachedOpId()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<CatalogListArgs, IReadOnlyList<ModelListItem>>(
            (_, args) =>
            {
                Assert.False(args.IncludeCachePath);
                return new List<ModelListItem>();
            });
        var sut = new IpcModelCatalogService(new FakeFoundryDaemonGateway(client));

        await sut.ListCachedAsync();

        Assert.Equal("catalog.list-cached", client.Calls[0].OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ListLoadedAsync_UsesModelListLoadedOpId()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, IReadOnlyList<ModelListItem>>(
            (_, _) => new List<ModelListItem>());
        var sut = new IpcModelCatalogService(new FakeFoundryDaemonGateway(client));

        await sut.ListLoadedAsync();

        Assert.Equal("model.list-loaded", client.Calls[0].OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAsync_PassesAliasAsLookupArgs()
    {
        var client = new FakeIpcClient();
        var detail = new ModelDetail { Alias = "qwen", Id = "qwen:1", DisplayName = "Qwen" };
        client.EnqueueResponse<ModelLookupArgs, ModelDetail?>((_, args) =>
        {
            Assert.Equal("qwen", args.AliasOrId);
            return detail;
        });
        var sut = new IpcModelCatalogService(new FakeFoundryDaemonGateway(client));

        var actual = await sut.GetAsync("qwen");

        Assert.Same(detail, actual);
        Assert.Equal("model.info", client.Calls[0].OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task RegisterAsync_UsesRegisterOpAndForwardsMetadata()
    {
        var client = new FakeIpcClient();
        var detail = new ModelDetail { Alias = "local", Id = "local:1", DisplayName = "Local" };
        client.EnqueueResponse<ModelRegisterArgs, ModelDetail>((_, args) =>
        {
            Assert.Equal(@"C:\models\local", args.ModelPath);
            Assert.Equal("local:1", args.ModelId);
            Assert.Equal("chat-completion", args.Metadata.Task);
            return detail;
        });
        var sut = new IpcModelCatalogService(new FakeFoundryDaemonGateway(client));

        var actual = await sut.RegisterAsync(
            @"C:\models\local",
            "local:1",
            new ModelRegistrationMetadata("chat-completion"));

        Assert.Same(detail, actual);
        Assert.Equal("model.register", client.Calls[0].OpId);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("Category", "Unit")]
    public async Task RegisterAsync_RequestedCapabilitiesWithProtocol2Daemon_ThrowsBeforeRegistrationDispatch(
        bool toolCalling,
        bool reasoning)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (clientStream, serverStream) = DuplexPipePair.Create();
        await using var ownedClientStream = clientStream;
        await using var ownedServerStream = serverStream;
        var requests = new List<IpcRequest>();
        var metadata = new ModelRegistrationMetadata(
            "chat-completion",
            SupportsToolCalling: toolCalling,
            SupportsReasoning: reasoning);
        var serverTask = SimulateProtocol2DaemonAsync();
        var gateway = Substitute.For<IFoundryDaemonGateway>();
        gateway.TryConnectAsync(Arg.Any<CancellationToken>()).Returns(async call =>
            (IIpcClient?)await IpcClient.WrapStream(
                clientStream,
                "client-test",
                cancellationToken: call.Arg<CancellationToken>()));
        gateway.EnsureReadyAsync(
            Arg.Any<IIpcClient>(),
            Arg.Any<IProgress<DaemonStartupEvent>?>(),
            Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);
        var sut = new IpcModelCatalogService(gateway);

        var exception = await Record.ExceptionAsync(() => sut.RegisterAsync(
            @"C:\models\local", "local:1", metadata, timeout.Token));
        await serverTask;

        var mismatch = Assert.IsType<DaemonProtocolVersionMismatchException>(exception);
        Assert.Equal(ProtocolVersion.Current, mismatch.ExpectedVersion);
        Assert.Equal(2, mismatch.ActualVersion);
        Assert.Contains("foundry server stop", mismatch.Hint);
        Assert.Empty(requests);
        await gateway.DidNotReceive().EnsureReadyAsync(
            Arg.Any<IIpcClient>(),
            Arg.Any<IProgress<DaemonStartupEvent>?>(),
            Arg.Any<CancellationToken>());
        await gateway.DidNotReceive().ConnectAsync(
            Arg.Any<DaemonSpawnOptions?>(), Arg.Any<CancellationToken>());

        async Task SimulateProtocol2DaemonAsync()
        {
            await using var frames = NdjsonFramer.ReadFramesAsync(serverStream, timeout.Token)
                .GetAsyncEnumerator(timeout.Token);
            Assert.True(await frames.MoveNextAsync());
            var handshake = Assert.IsType<DaemonHandshakeMessage>(
                JsonSerializer.Deserialize(frames.Current.Span, IpcJsonContext.Default.IpcMessage));
            Assert.Equal(HandshakeRoles.Client, handshake.Role);
            await SendAsync(new DaemonHandshakeMessage(HandshakeRoles.Server, 2, "old-daemon"));

            while (await frames.MoveNextAsync())
            {
                var request = Assert.IsType<IpcRequest>(
                    JsonSerializer.Deserialize(frames.Current.Span, IpcJsonContext.Default.IpcMessage));
                requests.Add(request);
                Assert.Equal(IpcOps.ModelRegister, request.OpId);
                // A protocol-2 daemon can accept registration while silently ignoring
                // the new metadata. Return success rather than faking a rejection.
                var result = JsonSerializer.SerializeToElement(
                    new ModelDetail { Alias = "local", Id = "local:1", DisplayName = "Local" },
                    IpcDtosJsonContext.Default.ModelDetail);
                await SendAsync(new IpcResponse(request.OpId, result)
                {
                    CorrelationId = request.CorrelationId,
                });
            }
        }

        async Task SendAsync(IpcMessage message)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message, IpcJsonContext.Default.IpcMessage);
            await NdjsonFramer.WriteFrameAsync(serverStream, bytes, timeout.Token);
            await serverStream.FlushAsync(timeout.Token);
        }
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("Category", "Unit")]
    public void ModelRegisterArgs_SerializesMetadataWithSnakeCaseNames(bool? toolCalling, bool? reasoning)
    {
        var args = new ModelRegisterArgs(
            @"C:\models\local",
            "local:1",
            new ModelRegistrationMetadata(
                "chat-completion",
                "Local",
                "CPU",
                "CPUExecutionProvider",
                4096,
                toolCalling,
                reasoning));

        var json = JsonSerializer.Serialize(args, IpcDtosJsonContext.Default.ModelRegisterArgs);

        Assert.Contains("\"display_name\"", json);
        Assert.Contains("\"device_type\"", json);
        Assert.Contains("\"execution_provider\"", json);
        Assert.Contains("\"context_length\"", json);
        Assert.DoesNotContain("\"DisplayName\"", json);
        using var document = JsonDocument.Parse(json);
        var metadata = document.RootElement.GetProperty("metadata");
        Assert.Equal(toolCalling, metadata.GetProperty("supports_tool_calling").Deserialize<bool?>());
        Assert.Equal(reasoning, metadata.GetProperty("supports_reasoning").Deserialize<bool?>());
        var roundTripped = JsonSerializer.Deserialize(json, IpcDtosJsonContext.Default.ModelRegisterArgs);
        Assert.Equal(args, roundTripped);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ModelRegisterArgs_WithoutCapabilities_DeserializesAsUnspecified()
    {
        const string json = """
            {"model_path":"local","model_id":"local:1","metadata":{"task":"chat-completion"}}
            """;

        var args = JsonSerializer.Deserialize(json, IpcDtosJsonContext.Default.ModelRegisterArgs);

        Assert.NotNull(args);
        Assert.Null(args.Metadata.SupportsToolCalling);
        Assert.Null(args.Metadata.SupportsReasoning);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task UnregisterAsync_UsesUnregisterOp()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<ModelLookupArgs, EmptyArgs>((_, args) =>
        {
            Assert.Equal("local:1", args.AliasOrId);
            return new EmptyArgs();
        });
        var sut = new IpcModelCatalogService(new FakeFoundryDaemonGateway(client));

        await sut.UnregisterAsync("local:1");

        Assert.Equal("model.unregister", client.Calls[0].OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DownloadAsync_StreamsProgress_ToCallback_Until_ResponseFrame()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ModelDownloadArgs>((opId, args, ct) =>
        {
            Assert.True(args.Force);
            return FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Progress(opId, 25),
                FakeIpcClient.Progress(opId, 75),
                FakeIpcClient.EmptyResponse(opId),
            }, ct);
        });
        var observed = new List<double>();
        var progress = new TestProgress<double>(observed.Add);
        var sut = new IpcModelCatalogService(new FakeFoundryDaemonGateway(client));

        await sut.DownloadAsync("qwen", progress, force: true);

        Assert.Equal(new[] { 25d, 75d }, observed);
        Assert.Equal("model.download", client.Calls[0].OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DownloadAsync_ErrorFrame_ThrowsMappedFoundryException()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ModelDownloadArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Error(opId, "DOWNLOAD_FAILED", "disk full"),
            }, ct));
        var sut = new IpcModelCatalogService(new FakeFoundryDaemonGateway(client));

        // Unknown error kinds map to ServerException so ErrorClassifier emits
        // exit code 4 with the server-error hint.
        var ex = await Assert.ThrowsAsync<ServerException>(
            () => sut.DownloadAsync("qwen"));
        Assert.Contains("DOWNLOAD_FAILED", ex.Message);
        Assert.Contains("disk full", ex.Message);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task LoadAsync_AndUnloadAsync_AndRemoveFromCache_UseExpectedOpIds()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<ModelLookupArgs, EmptyArgs>((_, _) => new EmptyArgs());
        client.EnqueueResponse<ModelLookupArgs, EmptyArgs>((_, _) => new EmptyArgs());
        client.EnqueueResponse<ModelLookupArgs, EmptyArgs>((_, _) => new EmptyArgs());
        var sut = new IpcModelCatalogService(new FakeFoundryDaemonGateway(client));

        await sut.LoadAsync("qwen");
        await sut.UnloadAsync("qwen");
        await sut.RemoveFromCacheAsync("qwen");

        Assert.Equal("model.load", client.Calls[0].OpId);
        Assert.Equal("model.unload", client.Calls[1].OpId);
        Assert.Equal("cache.remove", client.Calls[2].OpId);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task GetAsync_BlankAlias_ThrowsArgumentException()
    {
        var sut = new IpcModelCatalogService(new FakeFoundryDaemonGateway(new FakeIpcClient()));

        await Assert.ThrowsAsync<ArgumentException>(() => sut.GetAsync("   "));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CatalogOperations_ConfigResolverWithoutPortOverride_OmitPortOnSpawn()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>(
            (_, _) => new DaemonWebUrlsResponse(new[] { "http://127.0.0.1:6000" }));
        IReadOnlyList<ModelListItem> models = new List<ModelListItem>();
        client.EnqueueResponse<EmptyArgs, IReadOnlyList<ModelListItem>>((_, _) => models);
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = false };
        var sut = new IpcModelCatalogService(
            gateway,
            config: new TestConfigResolver(cacheDirectory: @"C:\Models"));

        await sut.ListAsync();

        Assert.Single(gateway.ConnectSpawnOptions);
        Assert.Null(gateway.ConnectSpawnOptions[0]!.Port);
        Assert.Equal(@"C:\Models", gateway.ConnectSpawnOptions[0]!.CacheDirectory);
        Assert.Equal(FoundryConfig.DefaultLogLevel, gateway.ConnectSpawnOptions[0]!.LogLevel);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CatalogOperations_ConfigResolverWithPortOverride_ForwardsPortOnSpawn()
    {
        var client = new FakeIpcClient();
        client.EnqueueResponse<EmptyArgs, DaemonWebUrlsResponse>(
            (_, _) => new DaemonWebUrlsResponse(new[] { "http://127.0.0.1:6500" }));
        IReadOnlyList<ModelListItem> models = new List<ModelListItem>();
        client.EnqueueResponse<EmptyArgs, IReadOnlyList<ModelListItem>>((_, _) => models);
        var gateway = new FakeFoundryDaemonGateway(client) { DaemonAvailable = false };
        var sut = new IpcModelCatalogService(gateway, config: new TestConfigResolver(portOverride: 6500));

        await sut.ListAsync();

        Assert.Single(gateway.ConnectSpawnOptions);
        Assert.Equal(6500, gateway.ConnectSpawnOptions[0]!.Port);
    }

    private sealed class TestProgress<T> : IProgress<T>
    {
        private readonly Action<T> _onReport;
        public TestProgress(Action<T> onReport) => _onReport = onReport;
        public void Report(T value) => _onReport(value);
    }

    private sealed class TestConfigResolver : IConfigResolver
    {
        private readonly int? _portOverride;
        private readonly string? _cacheDirectory;

        public TestConfigResolver(int? portOverride = null, string? cacheDirectory = null)
        {
            _portOverride = portOverride;
            _cacheDirectory = cacheDirectory;
        }

        public int ResolveServerPort(int? cliOverride = null) => cliOverride ?? _portOverride ?? FoundryConfig.DefaultServerPort;
        public int? ResolveServerPortOverride(int? cliOverride = null) => cliOverride ?? _portOverride;
        public string? ResolveCacheDirectory(string? cliOverride = null) => cliOverride ?? _cacheDirectory;
        public TimeSpan? ResolveIdleTimeout(int? cliOverrideMinutes = null) =>
            cliOverrideMinutes is { } minutes ? TimeSpan.FromMinutes(minutes) : null;
        public string ResolveLogLevel(string? cliOverride = null) => cliOverride ?? FoundryConfig.DefaultLogLevel;
        public bool ResolveNoColor() => false;
        public bool ResolveForceColor() => false;
    }
}
