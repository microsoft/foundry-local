// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using System.Reflection;
using Foundry.Core.Services;
using Foundry.Core.Versioning;

namespace Foundry.Core.Tests;

public class VersionServiceTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void BundledVersion_MatchesTheBuiltVersion()
    {
        var metadata = typeof(ComponentVersionManifest).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
        Assert.NotNull(metadata);
        Assert.Equal(metadata.InformationalVersion, ComponentVersionManifest.CliVersion);
        Assert.Equal(metadata.InformationalVersion, ComponentVersionManifest.DaemonVersion);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetVersion_ReturnsNonEmptyString()
    {
        // Arrange
        var service = new VersionService(typeof(VersionServiceTests).Assembly);

        // Act
        var version = service.GetVersion();

        // Assert
        Assert.False(string.IsNullOrEmpty(version));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetVersion_MatchesVersionPattern()
    {
        // Arrange
        var service = new VersionService(typeof(VersionServiceTests).Assembly);

        // Act
        var version = service.GetVersion();

        // Assert — should match semver pattern
        Assert.Matches(@"^\d+\.\d+\.\d+", version);
    }
}
