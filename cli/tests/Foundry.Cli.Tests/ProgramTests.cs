// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.CommandLine;
using Foundry.Cli.Commands.Chat;
using Foundry.Core.Platform;
using Microsoft.Extensions.DependencyInjection;

namespace Foundry.Cli.Tests;

public class ProgramRootCommandTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void BuildRootCommand_RegistersModelAndConfigSubcommands()
    {
        var root = Program.BuildRootCommand();

        var names = root.Subcommands.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("model", names);
        Assert.Contains("config", names);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void BuildRootCommand_RegistersOutputOption()
    {
        var root = Program.BuildRootCommand();

        Assert.Contains(root.Options, o => o.Name == "--output");
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(new[] { "--output", "json" }, OutputMode.Json)]
    [InlineData(new[] { "-o", "json" }, OutputMode.Json)]
    [InlineData(new[] { "--output", "text" }, OutputMode.Text)]
    [InlineData(new[] { "-o", "text" }, OutputMode.Text)]
    [InlineData(new string[0], OutputMode.Text)] // default
    public void OutputOption_ParsesValueOrDefaultsToText(string[] args, OutputMode expected)
    {
        var root = Program.BuildRootCommand();

        var parseResult = root.Parse(args);

        var actual = parseResult.GetValue(Program.OutputOption);
        Assert.Equal(expected, actual);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void OutputOption_InvalidValue_ProducesParseError()
    {
        var root = Program.BuildRootCommand();

        var parseResult = root.Parse(["--output", "yaml"]);

        Assert.NotEmpty(parseResult.Errors);
    }
}

public class ProgramUnknownCommandTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task Main_UnknownCommand_ReturnsExitCodeTwo()
    {
        var (exitCode, _) = await CaptureStderrAsync(["bogus"]);
        Assert.Equal(2, exitCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Main_UnknownCommand_WritesHelpHintToStderr()
    {
        var (_, stderr) = await CaptureStderrAsync(["bogus"]);
        Assert.Contains("foundry --help", stderr, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Main_TypoForModel_SuggestsModel()
    {
        var (exitCode, stderr) = await CaptureStderrAsync(["mdoel"]);
        Assert.Equal(2, exitCode);
        Assert.Contains("Did you mean 'model'?", stderr, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Main_TypoForConfig_SuggestsConfig()
    {
        var (exitCode, stderr) = await CaptureStderrAsync(["confog"]);
        Assert.Equal(2, exitCode);
        Assert.Contains("Did you mean 'config'?", stderr, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Main_FarFromAnyCommand_OmitsSuggestion()
    {
        var (exitCode, stderr) = await CaptureStderrAsync(["xyzzyfoobar"]);
        Assert.Equal(2, exitCode);
        Assert.DoesNotContain("Did you mean", stderr, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Main_UnknownOptionMixedWithTypo_DoesNotMaskOptionError()
    {
        // `--bogus` is the real problem here — the parser's "unrecognized option"
        // story should not be hijacked by a "did you mean 'model'?" hint about the
        // trailing token.
        var (_, stderr) = await CaptureStderrAsync(["--bogus", "mdoel"]);
        Assert.DoesNotContain("Did you mean 'model'?", stderr, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Main_InvalidOutputValue_DoesNotTriggerCommandSuggestion()
    {
        // Parser-level argument-validation failure — we should defer to the parser,
        // not write our own "Unknown command" line.
        var (_, stderr) = await CaptureStderrAsync(["--output", "yaml"]);
        Assert.DoesNotContain("Unknown command", stderr, StringComparison.Ordinal);
        // Tightened on purpose: the parser may legitimately emit its own
        // "Did you mean one of the following: text, json" line for the enum value.
        // What we want to verify is that WE don't add a top-level command suggestion.
        Assert.DoesNotContain("Did you mean 'model'", stderr, StringComparison.Ordinal);
        Assert.DoesNotContain("Did you mean 'config'", stderr, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Main_DoubleDashThenTypo_StillSuggests()
    {
        // After `--`, the parser routes following tokens to UnmatchedTokens as
        // positionals — so the suggestion should still fire.
        var (exitCode, stderr) = await CaptureStderrAsync(["--", "mdoel"]);
        Assert.Equal(2, exitCode);
        Assert.Contains("Did you mean 'model'?", stderr, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Main_DoubleDashAlone_DoesNotTriggerSuggestion()
    {
        var (_, stderr) = await CaptureStderrAsync(["--"]);
        Assert.DoesNotContain("Unknown command", stderr, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryDetectUnknownTopLevelCommand_KnownCommand_ReturnsFalse()
    {
        var root = Program.BuildRootCommand();

        var handled = Program.TryDetectUnknownTopLevelCommand(
            root.Parse(["model"]), out var attempted, out var suggestion);

        Assert.False(handled);
        Assert.Equal(string.Empty, attempted);
        Assert.Null(suggestion);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryDetectUnknownTopLevelCommand_HelpAndVersion_ReturnFalse()
    {
        var root = Program.BuildRootCommand();

        Assert.False(Program.TryDetectUnknownTopLevelCommand(root.Parse(["--help"]), out _, out _));
        Assert.False(Program.TryDetectUnknownTopLevelCommand(root.Parse(["--version"]), out _, out _));
        Assert.False(Program.TryDetectUnknownTopLevelCommand(root.Parse(["--output", "json"]), out _, out _));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryDetectUnknownTopLevelCommand_UnmatchedOptionPresent_ReturnsFalse()
    {
        var root = Program.BuildRootCommand();

        var handled = Program.TryDetectUnknownTopLevelCommand(
            root.Parse(["--bogus", "mdoel"]), out _, out _);

        Assert.False(handled);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryDetectUnknownTopLevelCommand_SubcommandInvocation_ReturnsFalse()
    {
        var root = Program.BuildRootCommand();

        // Once the parser has already matched a subcommand, top-level fuzzy matching
        // is not our concern — defer to the subcommand's own pipeline.
        var handled = Program.TryDetectUnknownTopLevelCommand(
            root.Parse(["model", "bogus"]), out _, out _);

        Assert.False(handled);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryDetectUnknownTopLevelCommand_TypoForModel_YieldsModelSuggestion()
    {
        var root = Program.BuildRootCommand();

        var handled = Program.TryDetectUnknownTopLevelCommand(
            root.Parse(["mdoel"]), out var attempted, out var suggestion);

        Assert.True(handled);
        Assert.Equal("mdoel", attempted);
        Assert.Equal("model", suggestion);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void TryDetectUnknownTopLevelCommand_FarFromAnyCommand_YieldsNullSuggestion()
    {
        var root = Program.BuildRootCommand();

        var handled = Program.TryDetectUnknownTopLevelCommand(
            root.Parse(["xyzzyfoobar"]), out var attempted, out var suggestion);

        Assert.True(handled);
        Assert.Equal("xyzzyfoobar", attempted);
        Assert.Null(suggestion);
    }

    private static async Task<(int ExitCode, string Stderr)> CaptureStderrAsync(string[] args)
    {
        var originalErr = Console.Error;
        using var writer = new StringWriter();
        Console.SetError(writer);
        try
        {
            var exitCode = await Program.Main(args);
            return (exitCode, writer.ToString());
        }
        finally
        {
            Console.SetError(originalErr);
        }
    }
}

public class ProgramHelpTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task Main_WithHelpFlag_ReturnsZeroAndListsKnownCommands()
    {
        var originalOut = Console.Out;
        using var writer = new StringWriter();
        Console.SetOut(writer);
        try
        {
            var exit = await Program.Main(["--help"]);
            var output = writer.ToString();

            Assert.Equal(0, exit);
            Assert.Contains("model", output, StringComparison.Ordinal);
            Assert.Contains("config", output, StringComparison.Ordinal);
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Main_NoArguments_RendersHelpAndExitsZero()
    {
        // Bare `foundry` is the discovery path for new users — it must show
        // root help, not the parser's "Required command was not provided"
        // error (which previously exited 2).
        var originalOut = Console.Out;
        var originalErr = Console.Error;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var exit = await Program.Main([]);

            Assert.Equal(0, exit);
            Assert.Contains("Usage:", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains("model", stdout.ToString(), StringComparison.Ordinal);
            Assert.Equal(string.Empty, stderr.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalErr);
        }
    }

    public static IEnumerable<object[]> CommandHelpPaths()
    {
        var root = Program.BuildRootCommand();
        yield return new object[] { Array.Empty<string>() };

        foreach (var path in Walk(root, Array.Empty<string>()))
        {
            yield return new object[] { path };
        }

        static IEnumerable<string[]> Walk(Command command, string[] prefix)
        {
            foreach (var child in command.Subcommands)
            {
                var path = prefix.Concat([child.Name]).ToArray();
                yield return path;
                foreach (var descendant in Walk(child, path))
                {
                    yield return descendant;
                }
            }
        }
    }

    [Theory]
    [Trait("Category", "Unit")]
    [MemberData(nameof(CommandHelpPaths))]
    public async Task EveryCommand_WithHelpFlag_ReturnsUsageWithoutInvokingHandlers(string[] path)
    {
        var originalOut = Console.Out;
        var factoryInvocations = 0;
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        Console.SetOut(stdout);
        try
        {
            // The factory throws on first call so even partial command-handler
            // invocation that touches DI fails loudly. Counting invocations
            // also catches eager resolution paths that swallow the throw.
            ServiceProvider ThrowingFactory(OutputMode _)
            {
                factoryInvocations++;
                throw new InvalidOperationException("Help should not invoke command handlers or build the DI container.");
            }

            var args = path.Concat(["--help"]).ToArray();
            var exit = await Program.InvokeAsync(
                args,
                errorWriter: stderr,
                rootCommand: Program.BuildRootCommand(ThrowingFactory));
            var output = stdout.ToString();

            Assert.Equal(0, exit);
            Assert.Equal(0, factoryInvocations);
            Assert.False(string.IsNullOrWhiteSpace(output));
            Assert.Contains("Usage:", output, StringComparison.Ordinal);
            // stderr must stay empty for help — any classifier output here
            // means the parser escalated an error during help rendering.
            Assert.Equal(string.Empty, stderr.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }
}

public class ProgramDiCompositionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void ConfigureServices_MetricsWriterUsesCurrentStderrAfterReplacement()
    {
        var originalError = Console.Error;
        using var previous = new StringWriter();
        using var current = new StringWriter();
        try
        {
            Console.SetError(previous);
            using var services = Program.ConfigureServices();
            var writer = services.GetRequiredService<GenerationMetricsWriter>();
            Console.SetError(current);

            writer.Write(new GenerationResult(
                "answer",
                string.Empty,
                "stop",
                Usage: null,
                Timing: new GenerationTiming(null, TimeSpan.FromSeconds(1), 2),
                ResponseId: null));

            Assert.Empty(previous.ToString());
            Assert.Contains("output 2 tokens/sec", current.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Console.SetError(originalError);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConfigureServices_ResolvesPlatformServiceMatchingCurrentOS()
    {
        using var services = Program.ConfigureServices();
        var platform = services.GetRequiredService<IPlatformService>();

        var expected = PlatformServiceFactory.GetCurrentPlatform();
        var actual =
            platform is WindowsPlatformService ? PlatformKind.Windows :
            platform is MacPlatformService ? PlatformKind.MacOS :
            platform is LinuxPlatformService ? PlatformKind.Linux :
            (PlatformKind)(-1);

        Assert.Equal(expected, actual);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConfigureServices_PlatformServiceIsSingleton()
    {
        using var services = Program.ConfigureServices();
        var first = services.GetRequiredService<IPlatformService>();
        var second = services.GetRequiredService<IPlatformService>();
        Assert.Same(first, second);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConfigureServices_ResolvesNoiseSuppressorMatchingCurrentOS()
    {
        using var services = Program.ConfigureServices();
        var suppressor = services.GetRequiredService<INoiseSuppressor>();

        if (OperatingSystem.IsWindows())
        {
            Assert.IsType<Foundry.Core.Platform.Noise.WindowsNoiseSuppressor>(suppressor);
        }
        else
        {
            Assert.IsType<Foundry.Core.Platform.Noise.UnixNoiseSuppressor>(suppressor);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ConfigureServices_NoiseSuppressorIsSingleton()
    {
        using var services = Program.ConfigureServices();
        var first = services.GetRequiredService<INoiseSuppressor>();
        var second = services.GetRequiredService<INoiseSuppressor>();
        Assert.Same(first, second);
    }
}
