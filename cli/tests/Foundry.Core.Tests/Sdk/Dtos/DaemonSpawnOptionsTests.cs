// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License.

using Foundry.Core.Sdk.Dtos;

namespace Foundry.Core.Tests.Sdk.Dtos;

[Trait("Category", "Unit")]
public class DaemonSpawnOptionsTests
{
    [Fact]
    public void BuildArguments_NoOverrides_ReturnsEmpty()
    {
        var args = new DaemonSpawnOptions().BuildArguments();
        Assert.Empty(args);
    }

    [Fact]
    public void BuildArguments_PortOnly()
    {
        var args = new DaemonSpawnOptions(Port: 6000).BuildArguments();
        Assert.Equal(new[] { "--port", "6000" }, args);
    }

    [Fact]
    public void BuildArguments_IdleTimeoutOnly()
    {
        var args = new DaemonSpawnOptions(IdleTimeout: TimeSpan.FromMinutes(15)).BuildArguments();
        Assert.Equal(new[] { "--idle-timeout", "15" }, args);
    }

    [Fact]
    public void BuildArguments_PortAndIdleTimeout_AppearTogether()
    {
        var args = new DaemonSpawnOptions(Port: 5500, IdleTimeout: TimeSpan.FromMinutes(30)).BuildArguments();
        Assert.Equal(new[] { "--port", "5500", "--idle-timeout", "30" }, args);
    }

    [Fact]
    public void BuildArguments_NonPositiveIdleTimeout_IsSuppressed()
    {
        var args = new DaemonSpawnOptions(IdleTimeout: TimeSpan.Zero).BuildArguments();
        Assert.Empty(args);
    }

    [Fact]
    public void BuildArguments_FractionalMinutes_RoundedAwayFromZero()
    {
        var args = new DaemonSpawnOptions(IdleTimeout: TimeSpan.FromSeconds(90)).BuildArguments();
        Assert.Equal(new[] { "--idle-timeout", "2" }, args);
    }

    [Fact]
    public void BuildArguments_RelativeCacheDirectory_UsesCallingDirectory()
    {
        var cache = Path.Combine("my models", "cache");
        var args = new DaemonSpawnOptions(CacheDirectory: cache).BuildArguments();
        Assert.Equal(new[] { "--cache-directory", Path.Combine(Environment.CurrentDirectory, cache) }, args);
    }

    [Fact]
    public void BuildArguments_LogLevelOnly()
    {
        var args = new DaemonSpawnOptions(LogLevel: " DEBUG ").BuildArguments();
        Assert.Equal(new[] { "--log-level", "debug" }, args);
    }

    [Fact]
    public void BuildArguments_InvalidLogLevel_Throws()
    {
        Assert.Throws<Foundry.Core.Errors.FoundryException>(() =>
            new DaemonSpawnOptions(LogLevel: "trace").BuildArguments());
    }

    [Fact]
    public void BuildArguments_AllOverrides_AppearTogether()
    {
        var cache = Path.Combine(AppContext.BaseDirectory, "models");
        var args = new DaemonSpawnOptions(
            Port: 6000,
            IdleTimeout: TimeSpan.FromMinutes(15),
            CacheDirectory: cache,
            LogLevel: "debug").BuildArguments();

        Assert.Equal(
            new[] { "--port", "6000", "--idle-timeout", "15", "--cache-directory", cache, "--log-level", "debug" },
            args);
    }
}
