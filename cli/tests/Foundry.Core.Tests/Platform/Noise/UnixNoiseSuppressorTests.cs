// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Platform;
using Foundry.Core.Platform.Noise;

namespace Foundry.Core.Tests.Platform.Noise;

[Collection(NoiseSuppressorCollection.Name)]
public class UnixNoiseSuppressorTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void Suppress_SetsOrtEnvVars_RestoresOnDispose()
    {
        var origLog = Environment.GetEnvironmentVariable("ORT_LOG_LEVEL");
        var origGenai = Environment.GetEnvironmentVariable("ORTGENAI_LOG_ORT_LIB");
        try
        {
            Environment.SetEnvironmentVariable("ORT_LOG_LEVEL", "test-sentinel");
            Environment.SetEnvironmentVariable("ORTGENAI_LOG_ORT_LIB", null);

            var suppressor = new UnixNoiseSuppressor();
            using (suppressor.SuppressNativeOutput())
            {
                Assert.Equal("4", Environment.GetEnvironmentVariable("ORT_LOG_LEVEL"));
                Assert.Equal("1", Environment.GetEnvironmentVariable("ORTGENAI_LOG_ORT_LIB"));
            }

            Assert.Equal("test-sentinel", Environment.GetEnvironmentVariable("ORT_LOG_LEVEL"));
            Assert.Null(Environment.GetEnvironmentVariable("ORTGENAI_LOG_ORT_LIB"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORT_LOG_LEVEL", origLog);
            Environment.SetEnvironmentVariable("ORTGENAI_LOG_ORT_LIB", origGenai);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Suppress_WrapsConsoleStreams_RestoresOnDispose()
    {
        var origOut = Console.Out;
        var origError = Console.Error;

        var suppressor = new UnixNoiseSuppressor();
        using (suppressor.SuppressNativeOutput())
        {
            Assert.NotSame(origOut, Console.Out);
            Assert.NotSame(origError, Console.Error);
            // Drop-on-the-floor — must not throw, must not propagate to original writer.
            Console.WriteLine("this should be suppressed");
            Console.Error.WriteLine("this should be suppressed");
        }

        Assert.Same(origOut, Console.Out);
        Assert.Same(origError, Console.Error);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void Dispose_IsIdempotent()
    {
        var scope = new UnixNoiseSuppressor().SuppressNativeOutput();
        scope.Dispose();
        scope.Dispose(); // no throw
    }
}
