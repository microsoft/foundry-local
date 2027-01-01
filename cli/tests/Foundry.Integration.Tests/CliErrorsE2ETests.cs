// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Integration.Tests.Utilities;

namespace Foundry.Integration.Tests;

/// <summary>
/// E2E coverage for centralized error handling.
/// </summary>
public class CliErrorsE2ETests
{
    [Fact]
    [Trait("Category", "E2E")]
    public async Task InvalidEnumValue_ExitCodeTwo_NoStackTrace()
    {
        // Disable colour so the assertions don't have to grok ANSI escape bytes
        // streaming through the redirected stderr pipe.
        var env = new Dictionary<string, string> { ["FOUNDRYLOCAL_NO_COLOR"] = "1" };
        var result = await ProcessHelper.RunAsync(["--output", "yaml"], environmentVariables: env);

        Assert.Equal(2, result.ExitCode);
        Assert.Empty(result.StandardOutput);
        // Canonical status line: "● error: ..." (lowercase label after the glyph).
        Assert.Contains("error:", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("Hint:", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("foundry --help", result.StandardError, StringComparison.Ordinal);
        AssertNoStackTrace(result.StandardError);
        AssertNoStackTrace(result.StandardOutput);
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task UnknownCommand_ExitCodeTwo_PreservesDidYouMean()
    {
        var env = new Dictionary<string, string> { ["FOUNDRYLOCAL_NO_COLOR"] = "1" };
        var result = await ProcessHelper.RunAsync(["mdoel"], environmentVariables: env);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Unknown command: 'mdoel'", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("Did you mean 'model'?", result.StandardError, StringComparison.Ordinal);
        Assert.Contains("foundry --help", result.StandardError, StringComparison.Ordinal);
        AssertNoStackTrace(result.StandardError);
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task UnknownCommand_FarFromAny_OmitsSuggestion()
    {
        var env = new Dictionary<string, string> { ["FOUNDRYLOCAL_NO_COLOR"] = "1" };
        var result = await ProcessHelper.RunAsync(["xyzzyfoobar"], environmentVariables: env);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("Unknown command: 'xyzzyfoobar'", result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("Did you mean", result.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "E2E")]
    public async Task UnknownCommandWithJsonOutput_EmitsErrorEnvelope()
    {
        // Harness equivalent of "foundry mdoel --output json | ConvertFrom-Json".
        var result = await ProcessHelper.RunAsync(["--output", "json", "mdoel"]);

        Assert.Equal(2, result.ExitCode);
        var line = result.StandardError.Trim();
        // Must parse cleanly as a single JSON object — the ConvertFrom-Json contract.
        using var doc = System.Text.Json.JsonDocument.Parse(line);
        var error = doc.RootElement.GetProperty("error");
        Assert.Equal("UNKNOWN_COMMAND", error.GetProperty("code").GetString());
        Assert.Contains("mdoel", error.GetProperty("message").GetString());
    }

    private static void AssertNoStackTrace(string output)
    {
        Assert.DoesNotContain(" at Foundry.", output, StringComparison.Ordinal);
        Assert.DoesNotContain(" at System.", output, StringComparison.Ordinal);
        Assert.DoesNotContain("--- End of stack trace", output, StringComparison.Ordinal);
    }
}
