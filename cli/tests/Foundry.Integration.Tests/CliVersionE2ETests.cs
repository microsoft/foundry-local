// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Integration.Tests.Utilities;

namespace Foundry.Integration.Tests;

public class CliVersionE2ETests
{
    [Fact]
    [Trait("Category", "E2E")]
    public async Task Foundry_WithVersionFlag_ReturnsZeroExitCode()
    {
        // Act
        var result = await ProcessHelper.RunAsync(["--version"]);

        // Assert
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task Foundry_WithVersionFlag_OutputsVersionMatchingAssemblyPattern()
    {
        // Act
        var result = await ProcessHelper.RunAsync(["--version"]);

        // Assert
        Assert.Equal(0, result.ExitCode);
        var output = result.StandardOutput.Trim();

        // Version should match pattern: major.minor.patch or major.minor.patch+hash
        Assert.Matches(@"^\d+\.\d+\.\d+", output);
        Assert.Empty(result.StandardError);
    }
}
