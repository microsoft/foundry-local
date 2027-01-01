// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Daemon;

namespace Foundry.Core.Tests.Daemon;

/// <summary>
/// Tests for <see cref="DaemonPaths"/> — pure path resolution, including the
/// <c>FOUNDRY_HOME</c> env override.
/// </summary>
/// <remarks>
/// These tests mutate <c>FOUNDRY_HOME</c>. Run inside a per-test scope that
/// restores the original value to avoid bleeding into sibling tests.
/// </remarks>
[Collection(nameof(EnvironmentCollection))]
public class DaemonPathsTests
{
    [Fact]
    [Trait("Category", "Unit")]
    public void GetHome_HonorsFoundryHomeOverride()
    {
        using var scope = EnvironmentScope.SetFoundryHome("/tmp/custom-foundry-home");

        Assert.Equal("/tmp/custom-foundry-home", DaemonPaths.GetHome());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetHome_FallsBackToUserProfileDotFoundry_WhenOverrideUnset()
    {
        using var scope = EnvironmentScope.ClearFoundryHome();

        var home = DaemonPaths.GetHome();
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".foundry");

        Assert.Equal(expected, home);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetDiscoveryFilePath_IsHomeSlashDaemonJson()
    {
        using var scope = EnvironmentScope.SetFoundryHome(Path.Combine(Path.GetTempPath(), "fl-discovery-path"));

        Assert.Equal(
            Path.Combine(scope.Home, "daemon.json"),
            DaemonPaths.GetDiscoveryFilePath());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetLockFilePath_IsHomeSlashDaemonLock()
    {
        using var scope = EnvironmentScope.SetFoundryHome(Path.Combine(Path.GetTempPath(), "fl-lock-path"));

        Assert.Equal(
            Path.Combine(scope.Home, "daemon.lock"),
            DaemonPaths.GetLockFilePath());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetLegacyLogsDirectory_IsStateHomeSlashLogs()
    {
        using var scope = EnvironmentScope.SetFoundryHome(Path.Combine(Path.GetTempPath(), "fl-logs-path"));

        Assert.Equal(
            Path.Combine(scope.Home, "logs"),
            DaemonPaths.GetLegacyLogsDirectory());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void EnsureHome_CreatesDirectory()
    {
        var temp = Path.Combine(Path.GetTempPath(), $"fl-ensure-home-{Guid.NewGuid():N}");
        using var scope = EnvironmentScope.SetFoundryHome(temp);

        try
        {
            Assert.False(Directory.Exists(temp));

            var resolved = DaemonPaths.EnsureHome();

            Assert.Equal(temp, resolved);
            Assert.True(Directory.Exists(temp));
        }
        finally
        {
            if (Directory.Exists(temp))
            {
                Directory.Delete(temp, recursive: true);
            }
        }
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void GetHome_TreatsEmptyOverrideAsUnset()
    {
        using var scope = EnvironmentScope.SetFoundryHome("");

        // Empty string should fall through to the userprofile fallback;
        // this guards against a misconfigured shell that exports an empty var.
        var expected = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".foundry");

        Assert.Equal(expected, DaemonPaths.GetHome());
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void DaemonLogFileNamingConstants_MatchProductionFormat()
    {
        // These constants are wire-shared between the daemon-side
        // DaemonFileLoggerProvider (the writer) and the CLI-side `server logs`
        // resolver (the reader). Drift between the two surfaces as
        // "No daemon logs found" even when the daemon has been writing all
        // along — so pin the format here.
        Assert.Equal("foundrylocald-", DaemonPaths.DaemonLogFilePrefix);
        Assert.Equal(".log", DaemonPaths.DaemonLogFileExtension);
    }
}
