// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using System.CommandLine.Parsing;
using Foundry.Cli.Errors;
using Foundry.Core.Daemon.Ipc;
using Foundry.Core.Errors;

namespace Foundry.Cli.Tests.Errors;

public class UnknownCommandExceptionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Construct_WithSuggestion_HintIncludesSuggestionAndHelp()
    {
        var ex = new UnknownCommandException("mdoel", suggestion: "model");

        Assert.Equal(ErrorCode.UnknownCommand, ex.ErrorCode);
        Assert.Equal(2, ex.ExitCode);
        Assert.Equal("mdoel", ex.Attempted);
        Assert.Equal("model", ex.Suggestion);
        Assert.Equal("Unknown command: 'mdoel'", ex.Message);
        Assert.Contains("Did you mean 'model'?", ex.Hint!, StringComparison.Ordinal);
        Assert.Contains("foundry --help", ex.Hint!, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Construct_WithoutSuggestion_HintMentionsHelpOnly()
    {
        var ex = new UnknownCommandException("xyzzyfoobar", suggestion: null);

        Assert.Null(ex.Suggestion);
        Assert.DoesNotContain("Did you mean", ex.Hint!, StringComparison.Ordinal);
        Assert.Contains("foundry --help", ex.Hint!, StringComparison.Ordinal);
    }
}

public class InvalidArgumentsExceptionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Construct_FromParserErrors_ExposesMessages()
    {
        // Build a real ParseResult with errors by parsing a bad enum value.
        var root = Program.BuildRootCommand();
        var pr = root.Parse(["--output", "yaml"]);
        Assert.NotEmpty(pr.Errors);

        var ex = new InvalidArgumentsException(pr.Errors);

        Assert.Equal(ErrorCode.InvalidArgument, ex.ErrorCode);
        Assert.Equal(2, ex.ExitCode);
        Assert.Equal(pr.Errors.Count, ex.ParserMessages.Count);
        Assert.Contains("yaml", ex.Message, StringComparison.Ordinal);
        Assert.Equal(string.Join(Environment.NewLine, pr.Errors.Select(e => e.Message)), ex.Message);
        Assert.Contains("foundry --help", ex.Hint!, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Construct_FromSingleParserError_UsesMessageVerbatim()
    {
        // Construct a real ParseResult that yields exactly one error, by parsing
        // an invalid enum value against a minimal root with no required subcommand.
        var root = new RootCommand("test") { Program.OutputOption };
        var pr = root.Parse(["--output", "yaml"]);
        Assert.Single(pr.Errors);

        var ex = new InvalidArgumentsException(pr.Errors);

        Assert.Equal(pr.Errors[0].Message, ex.Message);
        Assert.Single(ex.ParserMessages);
    }
}

public class ProgramErrorMiddlewareTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task InvokeAsync_InvalidEnumValue_ExitTwo_RendersErrorAndHelpHint()
    {
        using var stderr = new StringWriter();

        var exit = await Program.InvokeAsync(["--output", "yaml"], stderr);

        Assert.Equal(2, exit);
        var output = stderr.ToString();
        // Canonical status line: "● error: ..." (glyph then bold label).
        Assert.Contains("error:", output, StringComparison.Ordinal);
        Assert.Contains("Hint:", output, StringComparison.Ordinal);
        Assert.Contains("foundry --help", output, StringComparison.Ordinal);
        // No raw stack trace.
        Assert.DoesNotContain(" at ", output, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InvokeAsync_UnknownCommand_ExitTwo_RendersStandardEnvelope()
    {
        using var stderr = new StringWriter();

        var exit = await Program.InvokeAsync(["mdoel"], stderr);

        Assert.Equal(2, exit);
        var output = stderr.ToString();
        Assert.Contains("error:", output, StringComparison.Ordinal);
        Assert.Contains("Unknown command: 'mdoel'", output, StringComparison.Ordinal);
        Assert.Contains("Did you mean 'model'?", output, StringComparison.Ordinal);
        Assert.Contains("foundry --help", output, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InvokeAsync_ThrowingHandler_NetworkException_ExitFive_NoStackTrace()
    {
        var (exit, stderr) = await RunWithThrowingCommandAsync(
            new HttpRequestException("can't connect", new System.Net.Sockets.SocketException()));

        Assert.Equal(5, exit);
        Assert.Contains("error:", stderr, StringComparison.Ordinal);
        Assert.Contains("Network connection failed.", stderr, StringComparison.Ordinal);
        Assert.Contains("Hint:", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain(" at ", stderr, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InvokeAsync_ThrowingHandler_ModelNotFound_ExitThree()
    {
        var (exit, stderr) = await RunWithThrowingCommandAsync(
            new ModelNotFoundException("phi-4-mini"));

        Assert.Equal(3, exit);
        Assert.Contains("phi-4-mini", stderr, StringComparison.Ordinal);
        Assert.Contains("foundry model list", stderr, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InvokeAsync_ThrowingHandler_TaskCanceled_ExitOneThirty_RendersNothing()
    {
        var (exit, stderr) = await RunWithThrowingCommandAsync(new TaskCanceledException());

        Assert.Equal(130, exit);
        // Cancellation is a clean exit — no error line.
        Assert.DoesNotContain("error:", stderr, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InvokeAsync_ExternalCancellation_ReachesCommandHandler()
    {
        var root = new RootCommand("test");
        root.Add(Program.OutputOption);
        var wait = new Command("wait", "waits for cancellation");
        var observedToken = CancellationToken.None;
        wait.SetAction(async (_, cancellationToken) =>
        {
            observedToken = cancellationToken;
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        });
        root.Add(wait);

        using var stderr = new StringWriter();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var exit = await Program.InvokeAsync(
            ["wait"],
            stderr,
            root,
            cts.Token);

        Assert.True(observedToken.CanBeCanceled);
        Assert.True(observedToken.IsCancellationRequested);
        Assert.Equal(130, exit);
        Assert.DoesNotContain("error:", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InvokeAsync_ThrowingHandler_UnknownException_ExitOne_HintsAtReport()
    {
        var (exit, stderr) = await RunWithThrowingCommandAsync(new InvalidOperationException("???"));

        Assert.Equal(1, exit);
        Assert.Contains("error:", stderr, StringComparison.Ordinal);
        Assert.Contains("An internal error occurred.", stderr, StringComparison.Ordinal);
        Assert.Contains("foundry report", stderr, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InvokeAsync_HandlerInternalError_ExitOne_ReportsWithoutRestart()
    {
        var (exit, stderr) = await RunWithThrowingCommandAsync(HandlerInternalError());

        Assert.Equal(1, exit);
        Assert.Contains("handler failed", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("foundry report", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server stop", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server start", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InvokeAsync_HandlerInternalErrorJson_IsOneReportGuidedDocumentWithoutRestart()
    {
        var (exit, stderr) = await RunWithThrowingCommandAsync(
            HandlerInternalError(),
            "--output",
            "json",
            "bang");

        Assert.Equal(1, exit);
        using var document = System.Text.Json.JsonDocument.Parse(stderr);
        var error = document.RootElement.GetProperty("error");
        Assert.Equal("INTERNAL_ERROR", error.GetProperty("code").GetString());
        Assert.Contains("foundry report", error.GetProperty("hint").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server stop", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server start", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Single(stderr.Trim().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InvokeAsync_ExplicitDaemonHealthError_RetainsRestartRemediation()
    {
        var exception = IpcErrorMapping.ToException(new IpcError(
            "daemon.status",
            IpcErrorKinds.ServerError,
            "The daemon health check failed.",
            default));

        var (exit, stderr) = await RunWithThrowingCommandAsync(exception);

        Assert.Equal(4, exit);
        Assert.Contains("foundry server stop", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("foundry server start", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InvokeAsync_GenerationLimit_ExitSeven_ShowsMaxTokensWithoutRestart()
    {
        var (exit, stderr) = await RunWithThrowingCommandAsync(
            new FoundryException(
                ErrorCode.GenerationLimit,
                "The model reached the output-token limit before producing visible assistant text.",
                "Increase --max-tokens and try again."));

        Assert.Equal(7, exit);
        Assert.Contains("output-token limit", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--max-tokens", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server stop", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server start", stderr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task InvokeAsync_GenerationLimitJson_IsSingleStableErrorDocument()
    {
        var (exit, stderr) = await RunWithThrowingCommandAsync(
            new FoundryException(
                ErrorCode.GenerationLimit,
                "The model reached the output-token limit before producing visible assistant text.",
                "Increase --max-tokens and try again."),
            "--output",
            "json",
            "bang");

        Assert.Equal(7, exit);
        using var document = System.Text.Json.JsonDocument.Parse(stderr);
        var error = document.RootElement.GetProperty("error");
        Assert.Equal("GENERATION_LIMIT", error.GetProperty("code").GetString());
        Assert.Contains("--max-tokens", error.GetProperty("hint").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("foundry server stop", stderr, StringComparison.OrdinalIgnoreCase);
        Assert.Single(stderr.Trim().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries));
    }

    private static FoundryException HandlerInternalError() =>
        IpcErrorMapping.ToException(new IpcError(
            "responses.complete",
            IpcErrorKinds.InternalError,
            "The handler failed without daemon-health evidence.",
            default));

    private static async Task<(int Exit, string Stderr)> RunWithThrowingCommandAsync(
        Exception toThrow,
        params string[] arguments)
    {
        var root = new RootCommand("test");
        root.Add(Program.OutputOption);
        var bang = new Command("bang", "throws for tests");
        bang.SetAction(new Func<ParseResult, int>(_ => throw toThrow));
        root.Add(bang);

        using var stderr = new StringWriter();
        var exit = await Program.InvokeAsync(
            arguments.Length == 0 ? ["bang"] : arguments,
            stderr,
            root);
        return (exit, stderr.ToString());
    }
}
