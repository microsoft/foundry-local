// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Linq;
using Foundry.Cli.Commands.Transcribe;

namespace Foundry.Cli.Tests.Commands.Transcribe;

[Trait("Category", "Unit")]
public class TranscribeRegistrationTests
{
    [Fact]
    public void RootCommand_RegistersTranscribe()
    {
        var root = Foundry.Cli.Program.BuildRootCommand();
        var transcribe = root.Subcommands.FirstOrDefault(c => c.Name == "transcribe");
        Assert.NotNull(transcribe);
        // Description should mention "speech" or "transcribe" so users discovering
        // it via --help know what it does.
        var description = transcribe!.Description ?? string.Empty;
        Assert.True(
            description.Contains("speech", StringComparison.OrdinalIgnoreCase)
            || description.Contains("transcribe", StringComparison.OrdinalIgnoreCase),
            $"transcribe description should mention 'speech' or 'transcribe'; got: '{description}'");
    }

    [Fact]
    public void TranscribeCommand_HasModelAndLanguageOptions()
    {
        var root = Foundry.Cli.Program.BuildRootCommand();
        var transcribe = root.Subcommands.First(c => c.Name == "transcribe");
        var optionNames = transcribe.Options.Select(o => o.Name).ToHashSet();
        Assert.Contains("--model", optionNames);
        Assert.Contains("--language", optionNames);
    }

    [Fact]
    public void TranscribeCommand_DoesNotDeclarePositionalArgument()
    {
        var root = Foundry.Cli.Program.BuildRootCommand();
        var transcribe = root.Subcommands.First(c => c.Name == "transcribe");
        // Decision: no positional file argument — files are added via /add
        // inside the session.
        Assert.Empty(transcribe.Arguments);
    }
}
