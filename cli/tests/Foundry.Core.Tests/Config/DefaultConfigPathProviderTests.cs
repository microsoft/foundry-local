// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Config;

namespace Foundry.Core.Tests.Config;

public class DefaultConfigPathProviderTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void NoEnvVar_UsesUserProfileDotFoundry()
    {
        var env = new FakeEnv();

        var paths = new DefaultConfigPathProvider(env);

        var expectedDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".foundry");
        Assert.Equal(expectedDir, paths.ConfigDirectory);
        Assert.Equal(Path.Combine(expectedDir, "config.json"), paths.ConfigFilePath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void HomeEnvVar_OverridesDirectory()
    {
        var custom = Path.Combine(Path.GetTempPath(), "custom-foundry-home");
        var env = new FakeEnv { [EnvironmentVariables.Home] = custom };

        var paths = new DefaultConfigPathProvider(env);

        Assert.Equal(custom, paths.ConfigDirectory);
        Assert.Equal(Path.Combine(custom, "config.json"), paths.ConfigFilePath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EmptyHomeEnvVar_FallsBackToDefault()
    {
        var env = new FakeEnv { [EnvironmentVariables.Home] = "" };

        var paths = new DefaultConfigPathProvider(env);

        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".foundry");
        Assert.Equal(expected, paths.ConfigDirectory);
    }
}
