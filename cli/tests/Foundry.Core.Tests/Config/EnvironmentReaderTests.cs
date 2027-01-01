// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Config;

namespace Foundry.Core.Tests.Config;

public class EnvironmentReaderTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void ProcessEnvironmentReader_ReadsCurrentProcessEnv()
    {
        var name = "FOUNDRY_TEST_ENV_" + Guid.NewGuid().ToString("N");
        var expected = "test-value-" + Guid.NewGuid().ToString("N");
        var previous = Environment.GetEnvironmentVariable(name);

        try
        {
            Environment.SetEnvironmentVariable(name, expected);
            Assert.Equal(expected, ProcessEnvironmentReader.Instance.Get(name));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void ProcessEnvironmentReader_ReturnsNullForMissing()
    {
        var unique = "FOUNDRY_TEST_ENV_" + Guid.NewGuid().ToString("N");
        Assert.Null(ProcessEnvironmentReader.Instance.Get(unique));
    }
}
