// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Integration.Tests.Utilities;
using System.Text.Json;

namespace Foundry.Integration.Tests;

/// <summary>
/// Gated end-to-end smoke for <c>foundry complete --image</c>. Runs only when
/// <c>FOUNDRYLOCAL_INTEGRATION_VISION_MODEL</c> is set to a multimodal model
/// alias / id that is cached on the host. Verifies the daemon's
/// <c>responses.complete</c> wire path returns non-empty text against a real
/// local Responses-API server.
/// </summary>
public sealed class VisionCompletionIntegrationTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string ModelEnvVar = "FOUNDRYLOCAL_INTEGRATION_VISION_MODEL";

    // Real 1×1 transparent PNG (~70 bytes). Sufficient for the CLI validator
    // (magic-byte + IHDR) and accepted by the upstream Responses server.
    private const string OnePixelPngBase64 =
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==";

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Complete_WithRegisteredLocalVisionModel_ReturnsNonEmptyText()
    {
        var modelPath = Environment.GetEnvironmentVariable("FOUNDRYLOCAL_INTEGRATION_BYOM_VISION_PATH");
        if (string.IsNullOrWhiteSpace(modelPath))
        {
            return;
        }

        Assert.True(File.Exists(Path.Combine(modelPath, "genai_config.json")),
            $"Missing GenAI configuration in {modelPath}");
        var root = Path.Combine(Path.GetTempPath(), $"foundry-byom-vision-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "cache"));
        var imagePath = Path.Combine(root, "image.png");
        await File.WriteAllBytesAsync(imagePath, Convert.FromBase64String(OnePixelPngBase64));
        var modelId = $"byom-vision-{Guid.NewGuid():N}-generic-cpu:1";
        var environment = new Dictionary<string, string>
        {
            ["FOUNDRYLOCAL_HOME"] = Path.Combine(root, "home"),
            ["FOUNDRY_HOME"] = Path.Combine(root, "home"),
            ["FOUNDRYLOCAL_SERVER_PORT"] = "0",
            ["FOUNDRYLOCAL_NO_COLOR"] = "1",
        };

        async Task<ProcessResult> InvokeAsync(params string[] arguments)
        {
            var result = await ProcessHelper.RunAsync(arguments, workingDirectory: root,
                timeout: TimeSpan.FromMinutes(5), environmentVariables: environment);
            output.WriteLine($"{string.Join(' ', arguments)}\nExit {result.ExitCode}\n{result.StandardOutput}\n{result.StandardError}");
            return result;
        }

        static void AssertSuccess(ProcessResult result) =>
            Assert.True(result.ExitCode == 0,
                $"Exit {result.ExitCode}. stdout: {result.StandardOutput} stderr: {result.StandardError}");

        var registered = false;
        var completed = false;
        try
        {
            AssertSuccess(await InvokeAsync("config", "set", "cache-directory", Path.Combine(root, "cache"), "--force"));
            AssertSuccess(await InvokeAsync("model", "register", Path.GetFullPath(modelPath), modelId,
                "--task", "vision-language-chat", "--device", "cpu"));
            registered = true;
            var result = await InvokeAsync("--output", "json", "complete", modelId,
                "--image", imagePath, "--max-tokens", "32", "Describe this image in one short sentence.");

            AssertSuccess(result);
            using var response = JsonDocument.Parse(result.StandardOutput);
            Assert.Equal(modelId, response.RootElement.GetProperty("model").GetString());
            Assert.False(string.IsNullOrWhiteSpace(response.RootElement.GetProperty("text").GetString()));
            completed = true;
            AssertSuccess(await InvokeAsync("model", "unload", modelId));
            AssertSuccess(await InvokeAsync("model", "unregister", modelId));
            registered = false;
        }
        finally
        {
            try
            {
                if (registered)
                {
                    var restarted = await InvokeAsync("server", "restart");
                    var unregistered = await InvokeAsync("model", "unregister", modelId);
                    if (completed)
                    {
                        AssertSuccess(restarted);
                        AssertSuccess(unregistered);
                    }
                }
            }
            finally
            {
                var stopped = await InvokeAsync("server", "stop");
                if (completed)
                {
                    AssertSuccess(stopped);
                }
            }
        }
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task Complete_WithImage_ReturnsNonEmptyText()
    {
        var model = Environment.GetEnvironmentVariable(ModelEnvVar);
        if (string.IsNullOrWhiteSpace(model))
        {
            // Gated — skip silently when the host hasn't opted in.
            return;
        }

        var imagePath = Path.Combine(Path.GetTempPath(), $"foundry-vision-fixture-{Guid.NewGuid():N}.png");
        await File.WriteAllBytesAsync(imagePath, Convert.FromBase64String(OnePixelPngBase64));

        try
        {
            var env = new Dictionary<string, string> { ["FOUNDRYLOCAL_NO_COLOR"] = "1" };
            var result = await ProcessHelper.RunAsync(
                ["complete", model, "--image", imagePath, "Describe this image in one short sentence."],
                timeout: TimeSpan.FromMinutes(5),
                environmentVariables: env);

            Assert.Equal(0, result.ExitCode);
            Assert.False(string.IsNullOrWhiteSpace(result.StandardOutput),
                $"Expected non-empty stdout. stderr: {result.StandardError}");
        }
        finally
        {
            try { File.Delete(imagePath); } catch { /* best-effort cleanup */ }
        }
    }
}
