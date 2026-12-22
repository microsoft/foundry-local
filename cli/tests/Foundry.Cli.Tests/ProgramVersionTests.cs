// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Cli;
using System.Text.RegularExpressions;

namespace Foundry.Cli.Tests;

public class ProgramVersionTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public async Task Main_WithVersionFlag_ReturnsZeroExitCode()
    {
        // Act
        var exitCode = await Program.Main(["--version"]);

        // Assert
        Assert.Equal(0, exitCode);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Main_WithVersionFlag_OutputsVersionString()
    {
        // Arrange
        var originalOut = Console.Out;
        using var writer = new StringWriter();
        Console.SetOut(writer);

        try
        {
            // Act
            await Program.Main(["--version"]);
            var output = writer.ToString().Trim();

            // Assert — version should match semver-ish pattern (e.g. 0.1.0 or 0.1.0+hash)
            Assert.Matches(@"^\d+\.\d+\.\d+", output);
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }
}
