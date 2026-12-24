// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Text.Json;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Daemon.Ipc.Contracts;
using Foundry.Core.Errors;
using Foundry.Core.Sdk.Dtos;
using Foundry.DaemonClient.Gateway;
using Foundry.DaemonClient.Sdk;
using Foundry.DaemonClient.Tests.TestDoubles;
using NSubstitute;

namespace Foundry.DaemonClient.Tests.Sdk;

public class IpcChatServiceTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResetWaitsForCleanup_ButDisposeOnlyWaitsForCloseAcknowledgment()
    {
        var client = new FakeIpcClient();
        QueueLegacyTerminalStream(client);
        QueueLegacyTerminalStream(client);
        QueueClose(client);
        QueueClose(client);
        var session = await new IpcChatService(new FakeFoundryDaemonGateway(client)).CreateSessionAsync("phi");
        await DrainAsync(session.StreamCompletionAsync([]));
        await session.ResetAsync();
        await DrainAsync(session.StreamCompletionAsync([]));
        await session.DisposeAsync();

        var closes = client.Calls.Where(call => call.OpId == IpcOps.ChatClose)
            .Select(call => JsonSerializer.SerializeToElement(
                (ChatCloseArgs)call.Args!, IpcDtosJsonContext.Default.ChatCloseArgs)).ToArray();
        Assert.Equal(2, closes.Length);
        Assert.True(closes[0].GetProperty("wait_for_cleanup").GetBoolean());
        Assert.False(closes[1].GetProperty("wait_for_cleanup").GetBoolean());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DisposeDuringAttach_PreventsRequestAndDisposesConnection()
    {
        var attached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeIpcClient();
        QueueLegacyTerminalStream(client);
        var gateway = Substitute.For<IFoundryDaemonGateway>();
        gateway.TryConnectAsync(Arg.Any<CancellationToken>()).Returns(client);
        gateway.EnsureReadyAsync(client, Arg.Any<IProgress<DaemonStartupEvent>>(), Arg.Any<CancellationToken>())
            .Returns(_ => { attached.TrySetResult(); return ready.Task; });
        var session = await new IpcChatService(gateway).CreateSessionAsync("phi");
        var stream = DrainAsync(session.StreamCompletionAsync([]));
        await attached.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var dispose = session.DisposeAsync().AsTask();
        var repeatedDispose = session.DisposeAsync().AsTask();
        ready.SetResult();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.WaitAsync(TimeSpan.FromSeconds(5)));
        await Task.WhenAll(dispose, repeatedDispose).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(client.Calls);
        Assert.True(client.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Unit")]
    public async Task ActiveStream_SerializesResetAndDispose_ClosesExactlyOnce(bool resetFirst)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeIpcClient();
        client.EnqueueStream<ChatCompleteArgs>((op, _, ct) => PausedStream(op, ct));
        QueueClose(client);
        var session = await new IpcChatService(new FakeFoundryDaemonGateway(client)).CreateSessionAsync("phi");
        var stream = DrainAsync(session.StreamCompletionAsync([]));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reset = resetFirst ? session.ResetAsync() : null;
        var dispose = session.DisposeAsync().AsTask();
        var repeatedDispose = session.DisposeAsync().AsTask();
        Assert.Same(dispose, repeatedDispose);
        Assert.False(dispose.IsCompleted);
        Assert.Single(client.Calls);
        release.SetResult();
        await stream.WaitAsync(TimeSpan.FromSeconds(5));
        if (reset is not null)
        {
            await Assert.ThrowsAsync<ObjectDisposedException>(() => reset.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        await Task.WhenAll(dispose, repeatedDispose).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Single(client.Calls, call => call.OpId == IpcOps.ChatClose);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => DrainAsync(session.StreamCompletionAsync([])));

        async IAsyncEnumerable<IpcMessage> PausedStream(string op,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            yield return RawResponse(op, "{}");
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task ResetDuringAttach_WaitsForStream_ThenRotatesId()
    {
        var attached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new FakeIpcClient();
        QueueLegacyTerminalStream(client);
        QueueLegacyTerminalStream(client);
        QueueClose(client);
        QueueClose(client);
        var gateway = Substitute.For<IFoundryDaemonGateway>();
        gateway.TryConnectAsync(Arg.Any<CancellationToken>()).Returns(client);
        gateway.EnsureReadyAsync(client, Arg.Any<IProgress<DaemonStartupEvent>>(), Arg.Any<CancellationToken>())
            .Returns(_ => { attached.TrySetResult(); return ready.Task; });
        await using var session = await new IpcChatService(gateway).CreateSessionAsync("phi");
        var stream = DrainAsync(session.StreamCompletionAsync([]));
        await attached.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var reset = session.ResetAsync();
        using var cancellation = new CancellationTokenSource();
        var cancelledStream = DrainAsync(session.StreamCompletionAsync([], cancellationToken: cancellation.Token));
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledStream);
        Assert.False(reset.IsCompleted);
        ready.SetResult();
        await Task.WhenAll(stream, reset).WaitAsync(TimeSpan.FromSeconds(5));
        await DrainAsync(session.StreamCompletionAsync([]));
        var args = client.Calls.Where(c => c.IsStreaming).Select(c => (ChatCompleteArgs)c.Args!).ToArray();
        Assert.Equal(2, args.Length);
        Assert.NotEqual(args[0].SessionId, args[1].SessionId);
        Assert.All(args, a => Assert.True(a.AllowCreate));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task CompleteCommand_RealDaemon_ReturnsVisibleAssistantText()
    {
        var cliPath = Environment.GetEnvironmentVariable("FOUNDRYLOCAL_INTEGRATION_CLI_PATH");
        var model = Environment.GetEnvironmentVariable("FOUNDRYLOCAL_INTEGRATION_CHAT_MODEL");
        var foundryHome = Environment.GetEnvironmentVariable("FOUNDRYLOCAL_INTEGRATION_FOUNDRY_HOME");
        var profileHome = Environment.GetEnvironmentVariable("FOUNDRYLOCAL_INTEGRATION_PROFILE_HOME");
        var port = Environment.GetEnvironmentVariable("FOUNDRYLOCAL_INTEGRATION_PORT");
        if (string.IsNullOrWhiteSpace(cliPath)
            || string.IsNullOrWhiteSpace(model)
            || string.IsNullOrWhiteSpace(foundryHome)
            || string.IsNullOrWhiteSpace(profileHome)
            || string.IsNullOrWhiteSpace(port))
        {
            return;
        }

        var environment = new Dictionary<string, string>
        {
            ["FOUNDRY_HOME"] = foundryHome,
            ["FOUNDRYLOCAL_HOME"] = profileHome,
            ["FOUNDRYLOCAL_SERVER_PORT"] = port,
            ["FOUNDRYLOCAL_NO_COLOR"] = "1",
        };

        try
        {
            var start = await RunCliAsync(cliPath, ["server", "start", "--port", port], environment);
            Assert.Equal(0, start.ExitCode);
            var load = await RunCliAsync(cliPath, ["model", "load", model], environment);
            Assert.Equal(0, load.ExitCode);

            var capped = await RunCliAsync(
                cliPath,
                ["complete", model, "Reply with exactly: INFERENCE_OK", "--max-tokens", "30"],
                environment);
            Assert.False(
                capped.ExitCode == 0 && string.IsNullOrWhiteSpace(capped.StandardOutput),
                "A completion must not report success with empty stdout.");

            var complete = await RunCliAsync(
                cliPath,
                [
                    "complete", model, "Reply with exactly: INFERENCE_OK",
                    "--max-tokens", "500", "--temperature", "0",
                ],
                environment);

            Assert.Equal(0, complete.ExitCode);
            Assert.Contains("INFERENCE_OK", complete.StandardOutput, StringComparison.OrdinalIgnoreCase);
            Assert.True(
                string.IsNullOrWhiteSpace(complete.StandardError),
                $"Expected empty stderr, got: {complete.StandardError}");
        }
        finally
        {
            await RunCliAsync(cliPath, ["server", "stop"], environment);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task CreateSessionAsync_ReturnsSession_WithoutContactingDaemon()
    {
        var client = new FakeIpcClient();
        var gateway = new FakeFoundryDaemonGateway(client);
        var sut = new IpcChatService(gateway);

        await using var session = await sut.CreateSessionAsync("qwen");

        Assert.NotNull(session);
        Assert.Equal(0, gateway.ConnectCount);
        Assert.Equal(0, gateway.EnsureReadyCount);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamCompletionAsync_DispatchesChatComplete_StreamsTokensThenCompletes()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ChatCompleteArgs>((opId, args, ct) =>
        {
            Assert.Equal("qwen", args.AliasOrId);
            Assert.Equal(2, args.Messages.Count);
            return FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.StreamEvent(opId, new ChatResponse { ContentDelta = "hello " }, IpcDtosJsonContext.Default.ChatResponse, "token"),
                FakeIpcClient.StreamEvent(opId, new ChatResponse { ContentDelta = "world" }, IpcDtosJsonContext.Default.ChatResponse, "token"),
                FakeIpcClient.Response(opId, new ChatResponse { ContentDelta = string.Empty, FinishReason = "stop" }, IpcDtosJsonContext.Default.ChatResponse),
            }, ct);
        });
        QueueClose(client);
        var gateway = new FakeFoundryDaemonGateway(client);
        var sut = new IpcChatService(gateway);

        await using var session = await sut.CreateSessionAsync("qwen");
        var deltas = new List<string>();
        await foreach (var chunk in session.StreamCompletionAsync(new[]
        {
            new ChatMessage { Role = ChatRole.System, Content = "be brief" },
            new ChatMessage { Role = ChatRole.User, Content = "hi" },
        }))
        {
            deltas.Add(chunk.ContentDelta);
        }

        Assert.Equal(new[] { "hello ", "world", string.Empty }, deltas);
        Assert.Equal(1, gateway.EnsureReadyCount);
        Assert.Equal("chat.complete", client.Calls[0].OpId);
    }

    [Theory]
    [InlineData("undefined")]
    [InlineData("missing-response")]
    [InlineData("null")]
    [InlineData("string")]
    [InlineData("array")]
    [InlineData("malformed-property")]
    [Trait("Category", "Unit")]
    public async Task StreamCompletionAsync_InvalidOrMissingTerminal_ThrowsServerException(
        string scenario)
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ChatCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(InvalidTerminalFrames(opId, scenario), ct));
        QueueClose(client);
        var sut = new IpcChatService(new FakeFoundryDaemonGateway(client));

        await using var session = await sut.CreateSessionAsync("qwen");
        var chunks = new List<ChatResponse>();

        var exception = await Assert.ThrowsAsync<ServerException>(async () =>
        {
            await foreach (var chunk in session.StreamCompletionAsync(
                [new ChatMessage { Role = ChatRole.User, Content = "hi" }]))
            {
                chunks.Add(chunk);
            }
        });

        var partial = Assert.Single(chunks);
        Assert.Equal("partial", partial.ContentDelta);
        Assert.Contains("terminal response", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("foundry report", exception.Hint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server", exception.Hint, StringComparison.OrdinalIgnoreCase);
        if (scenario == "malformed-property")
        {
            Assert.IsType<JsonException>(exception.InnerException);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamCompletionAsync_LegacyEmptyObject_ReturnsSyntheticTerminal()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ChatCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream([RawResponse(opId, "{}")], ct));
        QueueClose(client);
        var sut = new IpcChatService(new FakeFoundryDaemonGateway(client));

        await using var session = await sut.CreateSessionAsync("qwen");
        var chunks = new List<ChatResponse>();
        await foreach (var chunk in session.StreamCompletionAsync([]))
        {
            chunks.Add(chunk);
        }

        var terminal = Assert.Single(chunks);
        Assert.True(terminal.IsTerminal);
        Assert.Equal(string.Empty, terminal.ContentDelta);
        Assert.Null(terminal.FinishReason);
        Assert.Null(terminal.PromptTokens);
        Assert.Null(terminal.CompletionTokens);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamCompletionAsync_ValidV2Terminal_PreservesMetadata()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ChatCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(
                [
                    FakeIpcClient.Response(
                        opId,
                        new ChatResponse
                        {
                            ContentDelta = "aggregate",
                            FinishReason = "length",
                            PromptTokens = 11,
                            CompletionTokens = 7,
                            IsTerminal = true,
                        },
                        IpcDtosJsonContext.Default.ChatResponse),
                ],
                ct));
        QueueClose(client);
        var sut = new IpcChatService(new FakeFoundryDaemonGateway(client));

        await using var session = await sut.CreateSessionAsync("qwen");
        var chunks = new List<ChatResponse>();
        await foreach (var chunk in session.StreamCompletionAsync([]))
        {
            chunks.Add(chunk);
        }

        var terminal = Assert.Single(chunks);
        Assert.True(terminal.IsTerminal);
        Assert.Equal("aggregate", terminal.ContentDelta);
        Assert.Equal("length", terminal.FinishReason);
        Assert.Equal(11, terminal.PromptTokens);
        Assert.Equal(7, terminal.CompletionTokens);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamCompletionAsync_GenerationLimitFrame_ThrowsStableMappedError()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ChatCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Error(
                    opId,
                    IpcErrorKinds.GenerationLimit,
                    "The model reached the output-token limit before producing visible assistant text."),
            }, ct));
        QueueClose(client);
        var sut = new IpcChatService(new FakeFoundryDaemonGateway(client));

        await using var session = await sut.CreateSessionAsync("qwen");
        var enumerator = session.StreamCompletionAsync(new[]
        {
            new ChatMessage { Role = ChatRole.User, Content = "hi" },
        }).GetAsyncEnumerator();

        var ex = await Assert.ThrowsAsync<FoundryException>(
            async () => await enumerator.MoveNextAsync());
        Assert.Equal(ErrorCode.GenerationLimit, ex.ErrorCode);
        Assert.Equal(7, ex.ExitCode);
        Assert.Contains("output-token limit", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--max-tokens", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server stop", ex.Hint!, StringComparison.OrdinalIgnoreCase);
        await enumerator.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamCompletionAsync_DaemonNotReadyError_ThrowsDaemonNotReadyException()
    {
        var client = new FakeIpcClient();
        client.EnqueueStream<ChatCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Error(
                    opId,
                    IpcErrorKinds.DaemonNotReady,
                    "Daemon is initializing.",
                    System.Text.Json.JsonDocument.Parse("{\"state\":\"initializing\"}").RootElement),
            }, ct));
        QueueClose(client);
        var sut = new IpcChatService(new FakeFoundryDaemonGateway(client));

        await using var session = await sut.CreateSessionAsync("qwen");
        var enumerator = session.StreamCompletionAsync(new[]
        {
            new ChatMessage { Role = ChatRole.User, Content = "hi" },
        }).GetAsyncEnumerator();

        var ex = await Assert.ThrowsAsync<DaemonNotReadyException>(
            async () => await enumerator.MoveNextAsync());
        Assert.Equal(DaemonState.Initializing, ex.State);
        await enumerator.DisposeAsync();
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task StreamCompletionAsync_ForwardsCompletionOptionsInArgs()
    {
        ChatCompleteArgs? capturedArgs = null;
        var client = new FakeIpcClient();
        client.EnqueueStream<ChatCompleteArgs>((opId, args, ct) =>
        {
            capturedArgs = args;
            return FakeIpcClient.AsStream(new IpcMessage[]
            {
                FakeIpcClient.Response(opId, new ChatResponse { ContentDelta = string.Empty, FinishReason = "stop" }, IpcDtosJsonContext.Default.ChatResponse),
            }, ct);
        });
        QueueClose(client);
        var sut = new IpcChatService(new FakeFoundryDaemonGateway(client));

        await using var session = await sut.CreateSessionAsync("qwen");
        var options = new ChatCompletionOptions { MaxTokens = 128, Temperature = 0.2 };
        await foreach (var _ in session.StreamCompletionAsync(
            new[] { new ChatMessage { Role = ChatRole.User, Content = "hi" } },
            options))
        {
        }

        Assert.NotNull(capturedArgs);
        Assert.NotNull(capturedArgs!.Options);
        Assert.Equal(128, capturedArgs.Options!.MaxTokens);
        Assert.Equal(0.2, capturedArgs.Options.Temperature);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task SessionId_RotatesAndCleanupNeverSpawnsAfterDaemonLoss()
    {
        var client = new FakeIpcClient();
        for (var i = 0; i < 3; i++)
        {
            QueueLegacyTerminalStream(client);
        }
        var gateway = new FakeFoundryDaemonGateway(client);
        var session = await new IpcChatService(gateway).CreateSessionAsync("qwen");
        var turn = new[] { new ChatMessage { Role = ChatRole.User, Content = "hi" } };
        await DrainAsync(session.StreamCompletionAsync(turn));
        await DrainAsync(session.StreamCompletionAsync(turn));
        gateway.DaemonAvailable = false;
        await session.ResetAsync();
        gateway.DaemonAvailable = true;
        await DrainAsync(session.StreamCompletionAsync(turn));
        gateway.DaemonAvailable = false;
        await session.DisposeAsync();
        var sessionIds = client.Calls.Where(call => call.IsStreaming)
            .Select(call => ((ChatCompleteArgs)call.Args!).SessionId).ToArray();
        Assert.Equal(sessionIds[0], sessionIds[1]);
        Assert.NotEqual(sessionIds[1], sessionIds[2]);
        Assert.Equal(new[] { true, false, true },
            client.Calls.Where(call => call.IsStreaming).Select(call => ((ChatCompleteArgs)call.Args!).AllowCreate));
        Assert.Equal(0, gateway.ConnectCount);
        Assert.Equal(5, gateway.TryConnectCount);
        Assert.DoesNotContain(client.Calls, call => call.OpId == IpcOps.ChatClose);
    }
    private static async Task DrainAsync(IAsyncEnumerable<ChatResponse> response)
    {
        await foreach (var _ in response)
        {
        }
    }
    private static void QueueClose(FakeIpcClient client) =>
        client.EnqueueResponse<ChatCloseArgs, EmptyArgs>((_, _) => new EmptyArgs());

    private static void QueueLegacyTerminalStream(FakeIpcClient client) =>
        client.EnqueueStream<ChatCompleteArgs>((opId, _, ct) =>
            FakeIpcClient.AsStream([RawResponse(opId, "{}")], ct));

    private static IEnumerable<IpcMessage> InvalidTerminalFrames(string opId, string scenario)
    {
        yield return FakeIpcClient.StreamEvent(
            opId,
            new ChatResponse { ContentDelta = "partial" },
            IpcDtosJsonContext.Default.ChatResponse,
            "token");

        switch (scenario)
        {
            case "undefined":
                yield return new IpcResponse(opId, default);
                break;
            case "missing-response":
                break;
            case "null":
                yield return RawResponse(opId, "null");
                break;
            case "string":
                yield return RawResponse(opId, "\"done\"");
                break;
            case "array":
                yield return RawResponse(opId, "[]");
                break;
            case "malformed-property":
                yield return RawResponse(opId, """{"PromptTokens":"invalid"}""");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
        }
    }

    private static IpcResponse RawResponse(string opId, string json)
    {
        using var document = JsonDocument.Parse(json);
        return new IpcResponse(opId, document.RootElement.Clone());
    }

    private static async Task<CliResult> RunCliAsync(
        string cliPath,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string> environment)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = cliPath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }
        foreach (var (key, value) in environment)
        {
            startInfo.Environment[key] = value;
        }

        using var process = System.Diagnostics.Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Failed to start '{cliPath}'.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var standardOutput = process.StandardOutput.ReadToEndAsync(timeout.Token);
        var standardError = process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            return new CliResult(
                process.ExitCode,
                await standardOutput,
                await standardError);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
            throw new TimeoutException($"'{cliPath}' did not exit within three minutes.");
        }
    }

    private sealed record CliResult(int ExitCode, string StandardOutput, string StandardError);
}
