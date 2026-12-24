// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Integration.Tests.Utilities;

namespace Foundry.Integration.Tests;

/// <summary>
/// E2E coverage that the shipped binary advertises the new <c>--image</c>
/// flag on the chat and complete commands. Runs against the published binary
/// — guards against regressions in option wiring or help-text generation.
/// </summary>
public sealed class VisionFlagHelpE2ETests
{
    [Fact]
    [Trait("Category", "E2E")]
    public async Task Chat_Help_AdvertisesImageFlag()
    {
        var env = new Dictionary<string, string> { ["FOUNDRYLOCAL_NO_COLOR"] = "1" };
        var result = await ProcessHelper.RunAsync(["chat", "--help"], environmentVariables: env);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("--image", result.StandardOutput, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task Complete_Help_AdvertisesImageFlag()
    {
        var env = new Dictionary<string, string> { ["FOUNDRYLOCAL_NO_COLOR"] = "1" };
        var result = await ProcessHelper.RunAsync(["complete", "--help"], environmentVariables: env);

        Assert.Equal(0, result.ExitCode);
        Assert.Contains("--image", result.StandardOutput, StringComparison.Ordinal);
    }
}
